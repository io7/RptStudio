using System.Buffers.Binary;
using Majorsilence.Crystal.Model;
using OpenMcdf;
using SkiaSharp;

namespace RptStudio.Core;

internal sealed record NativePicture(byte[] Bitmap, int Width, int Height)
{
    // Stay inside the editor's 8 MiB JSON request and 16 MiB compound-file limits.
    internal const int MaxSource = 4 * 1024 * 1024;
    private const int MaxPixels = 2 * 1024 * 1024;
    private const int TwipsPerPixel = 15; // Canonical 96-DPI bitmap
    internal static readonly Guid StaticDib = new("00000316-0000-0000-c000-000000000046");

    internal static SKBitmap Decode(byte[]? source, out SKEncodedOrigin origin)
    {
        if (source == null || source.Length == 0 || source.Length > MaxSource)
            throw new ArgumentException("Choose a PNG, JPEG or BMP image of 4 MiB or less.");
        using var data = SKData.CreateCopy(source);
        using var codec = SKCodec.Create(data);
        if (codec == null || codec.EncodedFormat is not (SKEncodedImageFormat.Bmp or SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Png))
            throw new ArgumentException("Choose a PNG, JPEG or BMP picture.");
        int width = codec.Info.Width, height = codec.Info.Height;
        if (width < 1 || height < 1 || (long)width * height > MaxPixels)
            throw new ArgumentException("Choose a picture with at most 2,097,152 pixels.");
        if (codec.FrameCount > 1) throw new ArgumentException("Choose a single-frame picture.");

        var pixels = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        try
        {
            if (codec.GetPixels(pixels.Info, pixels.GetPixels()) != SKCodecResult.Success)
                throw new InvalidDataException("The picture could not be decoded completely.");
            origin = codec.EncodedOrigin;
            return pixels;
        }
        catch { pixels.Dispose(); throw; }
    }

    internal static NativePicture FromImage(byte[]? source)
    {
        using var pixels = Decode(source, out var origin);
        int width = pixels.Width, height = pixels.Height;
        bool transpose = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        int w = transpose ? height : width, h = transpose ? width : height;
        int stride = (3 * w + 3) & ~3;
        var bmp = new byte[54 + stride * h];
        bmp[0] = (byte)'B'; bmp[1] = (byte)'M';
        void Dword(int offset, int n) => BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(offset), n);
        Dword(2, bmp.Length);
        Dword(10, 54);
        Dword(14, 40);
        Dword(18, w);
        Dword(22, h);
        bmp[26] = 1; // One plane, 24-bit BI_RGB
        bmp[28] = 24;
        Dword(34, stride * h);
        Dword(38, 3780); Dword(42, 3780); // 96 DPI in pixels per metre
        byte[] decoded = pixels.Bytes;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                // JPEG orientation is independent of its stored scanline order.
                var (col, row) = origin switch
                {
                    SKEncodedOrigin.TopRight => (width - 1 - x, y),
                    SKEncodedOrigin.BottomRight => (width - 1 - x, height - 1 - y),
                    SKEncodedOrigin.BottomLeft => (x, height - 1 - y),
                    SKEncodedOrigin.LeftTop => (y, x),
                    SKEncodedOrigin.RightTop => (height - 1 - y, x),
                    SKEncodedOrigin.RightBottom => (height - 1 - y, width - 1 - x),
                    SKEncodedOrigin.LeftBottom => (y, width - 1 - x),
                    _ => (x, y)
                };
                int from = y * pixels.RowBytes + x * 4;
                int to = 54 + (h - 1 - row) * stride + col * 3;
                int white = 255 - decoded[from + 3];
                for (int channel = 0; channel < 3; channel++)
                    bmp[to + channel] = (byte)Math.Min(255, decoded[from + channel] + white);
            }
        }
        return new(bmp, w, h);
    }

    internal ObjectBounds Fit(ObjectBounds bounds, int pageWidth)
    {
        ArgumentNullException.ThrowIfNull(bounds);
        if (bounds.Width != 0 || bounds.Height != 0) return bounds;
        int remaining = (int)Math.Clamp(pageWidth - (long)bounds.Left, 1L, ushort.MaxValue);
        double unit = Math.Min(TwipsPerPixel, Math.Min((double)remaining / Width, (double)ushort.MaxValue / Height));
        return bounds with { Width = Math.Max(1, (int)Math.Round(Width * unit)), Height = Math.Max(1, (int)Math.Round(Height * unit)) };
    }

    internal static int Scale(int twips, int pixels, int dpi = 96) =>
        Math.Max(1, (int)Math.Round((double)twips * 1000 * dpi / (1440.0 * pixels)));

    internal static void RemoveUnused(Storage parent, ReportDefinitionPart part, int slot)
    {
        string name = FormattableString.Invariant($"Embedding {slot}");
        if (!part.Pictures.TryGetValue(slot, out var resource) || !resource.IsOle && !resource.IsStaticBitmap ||
            part.Records.Count(r => r.Tag == 189 && r.Data.Length >= 4 && r.ReadInt32BE(0) == slot) != 1 ||
            !parent.TryOpenStorage(name, out var storage)) return;
        // The placement goes in any case. Data that is too damaged to walk stays, unreferenced, as it cannot be freed safely.
        if (resource.IsOle && !TryErase(storage)) return;
        if (resource.IsOle || storage.EntryInfo.CLSID == StaticDib &&
            storage.EnumerateEntries().Select(e => e.Name).SequenceEqual(["CONTENTS"], StringComparer.OrdinalIgnoreCase))
            parent.Delete(name);
    }

    // Deleting a storage only frees its sectors. A document that the user removed must not stay in the file.
    private static bool TryErase(Storage removed)
    {
        try { Erase(removed); return true; }
        catch (Exception ex) when (ex is InvalidDataException or FileFormatException or IOException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private static void Erase(Storage removed)
    {
        NativeSubreport.CheckStorage(removed);
        var pending = new Stack<Storage>([removed]);
        byte[] zeros = new byte[65536];
        while (pending.TryPop(out var storage))
        {
            foreach (var entry in storage.EnumerateEntries())
            {
                if (entry.Type == EntryType.Storage) { pending.Push(storage.OpenStorage(entry.Name)); continue; }
                using var stream = storage.OpenStream(entry.Name);
                for (long left = stream.Length; left > 0; left -= zeros.Length)
                    stream.Write(zeros, 0, (int)Math.Min(left, zeros.Length));
            }
        }
    }

    internal static int FindSlot(ReportDefinitionPart part, Storage storage)
    {
        var references = part.Records.Where(r => r.Tag == 189 && r.Data.Length >= 4).Select(r => r.ReadInt32BE(0)).ToHashSet();
        int slot = 1;
        while (references.Contains(slot) || storage.ContainsEntry(FormattableString.Invariant($"Embedding {slot}"))) slot++;
        return slot;
    }

    internal void Store(Storage parent, int slot)
    {
        var storage = parent.CreateStorage(FormattableString.Invariant($"Embedding {slot}"));
        storage.CLSID = StaticDib;
        storage.CreationTime = storage.ModifiedTime = DateTime.FromFileTimeUtc(0);
        using var stream = storage.CreateStream("CONTENTS");
        stream.Write(Bitmap);
    }
}
