using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;
using SkiaSharp;

namespace RptStudio.Printing;

// A static picture or an OLE object prints the picture that the report stores for it. Without one that can be
// drawn, an empty frame keeps its place and a warning names the object. A linked file is never read, so a
// linked object also gets a warning: its picture can be older than the file.
internal static class PrintStoredPictures
{
    internal static IReadOnlyList<string> Apply(ReportDefinition report, ReportLayout layout)
    {
        var warnings = new List<string>();
        var drawn = new Dictionary<ImageObject, string?>(ReferenceEqualityComparer.Instance);
        // Several objects can place one stored picture. They share its bytes, which are decoded and checked once.
        var ready = new Dictionary<PictureResource, (byte[]? Bytes, string? Problem)>(ReferenceEqualityComparer.Instance);
        var visited = new HashSet<(ReportDefinition, bool)>();
        Visit(report, layout, "", "", true);
        return warnings;

        void Visit(ReportDefinition definition, ReportLayout scope, string path, string where, bool printed)
        {
            if (!visited.Add((definition, printed))) return;
            foreach (var section in definition.Sections)
                foreach (var item in section.Objects)
                {
                    bool hidden = PrintMissingColumns.Hidden(section) || PrintMissingColumns.Hidden(item), shown = printed && !hidden;
                    if (item is ImageObject { Source: ImageSourceKind.Embedded } picture)
                    {
                        if (!drawn.TryGetValue(picture, out var warning)) drawn.Add(picture, warning = Draw(picture, scope, where, hidden, ready));
                        if (shown && warning != null) warnings.Add(warning);
                    }
                    else if (item is SubreportObject { Report: { } child } sub)
                    {
                        string childPath = PrintData.ChildScope(path, sub);
                        if (scope.Subreports.FirstOrDefault(s => s.Id == childPath) is not { } nested) continue;
                        // The page has only the link of an on-demand subreport. Its own preview gives the warnings.
                        Visit(child, nested.Layout, childPath, nested.Name.Length == 0 ? " in an unnamed subreport" : $" in subreport \"{nested.Name}\"",
                            shown && !sub.OnDemand);
                    }
                }
        }
    }

    private static string? Draw(ImageObject picture, ReportLayout layout, string where, bool hidden,
        Dictionary<PictureResource, (byte[]? Bytes, string? Problem)> ready)
    {
        var stored = layout.Pictures.GetValueOrDefault(picture.EmbeddingIndex.ToString(System.Globalization.CultureInfo.InvariantCulture));
        string? problem = stored == null ? PictureResource.NoPicture : stored.Problem;
        if (stored?.DataUrl != null)
        {
            if (!ready.TryGetValue(stored, out var checkedPicture))
            {
                byte[] bytes = stored.TransparentPng ?? stored.Bytes!;
                ready.Add(stored, checkedPicture = (bytes, Decode(bytes)));
            }
            (picture.ImageData, problem) = checkedPicture;
            picture.MimeType = stored.TransparentPng == null ? stored.StoredMimeType : "image/png";
        }
        // The parser draws a metafile itself on Windows. It hands over any other picture without a check of its size.
        else if (problem is PictureResource.TooLarge or PictureResource.Damaged) picture.ImageData = null;
        else if (picture.ImageData != null) problem = Decode(picture.ImageData);

        var ole = stored?.Ole;
        string name = (ole == null ? "The picture" : ole.Linked ? "The linked OLE object" : "The embedded OLE object") +
            (picture.Name.Length == 0 ? "" : $" \"{picture.Name}\"") + where;
        string link = ole is not { Linked: true } ? "" : ole.Source == null
            ? " RptStudio never opens the linked file." : $" RptStudio never opens the linked file {ole.Source}.";
        if (problem == null) return link.Length == 0 ? null : $"{name} prints the picture that the report stores.{link}";
        if (problem == Partial) return $"{name} {PictureResource.Damaged}. Part of it can be missing.{link}";
        if (problem == PictureResource.Metafile && OperatingSystem.IsWindows()) problem = PictureResource.BadMetafile;
        picture.ImageData = hidden ? null : EmptyFrame(picture.Bounds);
        picture.MimeType = "image/png";
        return $"{name} {problem}, so its frame prints empty.{link}";
    }

    private const string Partial = "partial";

    // A stored header can promise pixels that are not there.
    private static string? Decode(byte[] bytes)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        if (codec == null) return PictureResource.Damaged;
        if ((long)codec.Info.Width * codec.Info.Height > PictureResource.MaxPixels) return PictureResource.TooLarge;
        using var pixels = new SKBitmap();
        if (!pixels.TryAllocPixels(new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul)))
            return PictureResource.TooLarge;
        return codec.GetPixels(pixels.Info, pixels.GetPixels()) switch
        {
            SKCodecResult.Success => null,
            SKCodecResult.IncompleteInput or SKCodecResult.ErrorInInput => Partial,
            _ => PictureResource.Damaged
        };
    }

    // The outline of the object at 144 dpi, transparent inside.
    private static byte[] EmptyFrame(ObjectBounds bounds)
    {
        double scale = Math.Min(0.1, 2000.0 / Math.Max(1, Math.Max(bounds.Width, bounds.Height)));
        using var bitmap = new SKBitmap(Math.Max(3, (int)(bounds.Width * scale)), Math.Max(3, (int)(bounds.Height * scale)));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.Transparent);
            using var pen = new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = 1, Color = SKColors.Gray };
            canvas.DrawRect(0.5f, 0.5f, bitmap.Width - 1, bitmap.Height - 1, pen);
        }
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return png.ToArray();
    }
}
