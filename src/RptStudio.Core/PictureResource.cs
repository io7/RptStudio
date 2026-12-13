using System.Buffers.Binary;
using OpenMcdf;
using SkiaSharp;

namespace RptStudio.Core;

public sealed record PictureResource(string? DataUrl, bool IsOle)
{
    internal (int Width, int Height, int DpiX, int DpiY)? Size { get; init; }

    internal bool IsStaticBitmap => Size.HasValue;
    internal byte[]? TransparentPng { get; private init; }
    internal string? StoredMimeType { get; private init; }
    internal int BudgetLength { get; private init; }

    // Some static DIBs carry straight alpha in the fourth byte. BMP decoders
    // can discard it. Use a lossless preview for both the designer and print.
    // The original bitmap, its dimensions and its native scale stay intact.
    internal static byte[]? TransparentBitmapPreview(byte[] bytes)
    {
        if (bytes.Length < 54 || !bytes.AsSpan(0, 2).SequenceEqual("BM"u8)) return null;
        int Int(int at) => BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at));
        int Short(int at) => BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at));
        if (Int(14) != 40 || Short(26) != 1 || Short(28) != 32 || Int(30) != 0) return null;
        int offset = Int(10), width = Int(18), rows = Int(22);
        if (offset < 54 || offset > bytes.Length || width < 1 || rows is 0 or int.MinValue) return null;
        int height = Math.Abs(rows);
        if ((long)width * height > (bytes.Length - offset) / 4) return null;
        int stride = width * 4;
        var source = bytes.AsSpan(offset, height * stride);
        bool visible = false, translucent = false;
        for (int i = 3; i < source.Length && !(visible && translucent); i += 4)
        {
            visible |= source[i] != 0;
            translucent |= source[i] != 255;
        }
        // All zeros are common reserved bytes in an opaque bitmap.
        if (!visible || !translucent) return null;
        using var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        var pixels = bitmap.GetPixelSpan();
        for (int y = 0; y < height; y++)
        {
            int from = rows < 0 ? y : height - y - 1;
            source.Slice(from * stride, stride).CopyTo(pixels.Slice(y * bitmap.RowBytes, stride));
        }
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return png?.ToArray();
    }

    private static (int, int, int, int)? BitmapSize(byte[] bytes)
    {
        if (bytes.Length < 54 || !bytes.AsSpan(0, 2).SequenceEqual("BM"u8)) return null;
        int Int(int at) => BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at));
        int Dpi(int at) => Int(at) == 0 ? 96 : (int)Math.Round(Int(at) * 0.0254);
        int width = Int(18), height = Int(22), x = Dpi(38), y = Dpi(42);
        return Int(14) >= 40 && width > 0 && height != 0 && height != int.MinValue && x is > 0 and <= 2400 && y is > 0 and <= 2400
            ? (width, Math.Abs(height), x, y) : null;
    }

    internal static PictureResource Read(Storage storage, int maxSize)
    {
        // A static DIB or metafile has its own OLE class. Other classes can also
        // supply a cached presentation. The designer never activates an OLE server.
        Guid type = storage.EntryInfo.CLSID;
        if (type == Guid.Empty && storage.TryOpenStream("\u0001CompObj", out var info))
        {
            using (info)
            {
                if (info.Length >= 28)
                {
                    Span<byte> header = stackalloc byte[28];
                    info.ReadExactly(header);
                    type = new Guid(header[12..]);
                }
            }
        }
        bool isOle = type != Guid.Empty && type != new Guid("00000315-0000-0000-c000-000000000046") &&
            type != new Guid("00000316-0000-0000-c000-000000000046");
        if (!storage.TryOpenStream("CONTENTS", out var contents)) return new(null, isOle);
        using (contents)
        {
            if (contents.Length < 8 || contents.Length > maxSize) return new(null, isOle);
            Span<byte> signature = stackalloc byte[8];
            contents.ReadExactly(signature);
            string? mime = signature switch
            {
                [0x42, 0x4d, ..] => "image/bmp", [0xff, 0xd8, 0xff, ..] => "image/jpeg",
                [0x89, 0x50, 0x4e, 0x47, 13, 10, 26, 10] => "image/png",
                [0x47, 0x49, 0x46, 0x38, 0x37 or 0x39, 0x61, ..] => "image/gif", _ => null
            };
            if (mime is null) return new(null, isOle);
            var bytes = new byte[(int)contents.Length];
            signature.CopyTo(bytes);
            contents.ReadExactly(bytes.AsSpan(8));
            var size = isOle ? null : BitmapSize(bytes);
            var png = size.HasValue ? TransparentBitmapPreview(bytes) : null;
            // A smaller preview must not lower the original picture budget.
            string prefix = $"data:{mime};base64,";
            var url = (png == null ? prefix : "data:image/png;base64,") + Convert.ToBase64String(png ?? bytes);
            return new(url, isOle)
            {
                Size = size, TransparentPng = png, StoredMimeType = mime,
                BudgetLength = Math.Max(url.Length, prefix.Length + (bytes.Length + 2) / 3 * 4)
            };
        }
    }
}
