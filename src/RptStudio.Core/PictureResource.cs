using System.Buffers.Binary;
using OpenMcdf;
using SkiaSharp;

namespace RptStudio.Core;

public sealed record PictureResource(string? DataUrl, bool IsOle)
{
    private static readonly Guid StaticMetafile = new("00000315-0000-0000-c000-000000000046");

    // What the object says when the editors and the PDF have no picture of it to draw. Follows its name in a sentence.
    internal const string NoPicture = "has no stored picture", Damaged = "has a damaged stored picture",
        TooLarge = "has a stored picture that is too large to draw", UnknownFormat = "has a stored picture in a format that RptStudio cannot draw",
        Metafile = "stores its picture as a Windows metafile, which RptStudio draws only when it prints on Windows",
        BadMetafile = "has a stored Windows metafile that RptStudio cannot draw";
    // A 600 dpi letter-size scan has 34 million pixels. A few bytes can claim any number of them.
    internal const long MaxPixels = 64L * 1024 * 1024;
    private const string PngPrefix = "data:image/png;base64,";

    /// <summary>The length of the data URL of a PNG file with this many bytes.</summary>
    internal static long PngUrlLength(long bytes) => PngPrefix.Length + (bytes + 2) / 3 * 4;

    internal (int Width, int Height, int DpiX, int DpiY)? Size { get; init; }

    internal bool IsStaticBitmap => Size.HasValue;
    /// <summary>A bitmap or metafile in a storage that holds nothing else.</summary>
    internal bool IsPictureAlone { get; private init; }
    internal byte[]? TransparentPng { get; private init; }
    internal string? StoredMimeType { get; private init; }
    internal int BudgetLength { get; private init; }
    internal NativeOleObject? Ole { get; private init; }
    /// <summary>Why there is no picture to draw, or null when there is one.</summary>
    internal string? Problem { get; private init; }

    internal byte[]? Bytes => DataUrl is { } url ? Convert.FromBase64String(url[(url.IndexOf(',') + 1)..]) : null;

    internal string? Detail
    {
        get
        {
            var lines = new List<string>();
            if (Ole is { } ole)
            {
                string kind = ole.Linked ? "Linked object" : "Embedded object";
                lines.Add(ole.Type == null ? kind : kind + ": " + ole.Type);
                if (ole.Linked) lines.Add($"Linked file: {ole.Source ?? "not readable"}. RptStudio never opens it.");
            }
            if (Problem != null) lines.Add($"It {Problem}.");
            return lines.Count == 0 ? null : string.Join("\n", lines);
        }
    }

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
        bool isOle = false;
        int read = 0; // Counts against the report's picture budget, also when nothing usable was found.
        NativeOleObject? ole = null;
        try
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
            isOle = type != Guid.Empty && type != StaticMetafile && type != NativePicture.StaticDib;
            ole = NativeOleObject.Read(storage, type, ref read);
            isOle |= ole.Linked;
            if (!isOle) ole = null;

            bool alone = !isOle && storage.EnumerateEntries().All(e => e.Type == EntryType.Stream &&
                e.Name.ToUpperInvariant() is "CONTENTS" or "\u0001COMPOBJ" or "\u0001OLE");
            var (bytes, mime, problem) = Contents(storage, maxSize, type, ref read);
            bool presentation = bytes == null;
            if (presentation)
            {
                bytes = NativeOleObject.Presentation(storage, maxSize, ref read, out string? other);
                if (bytes == null) return new(null, isOle) { Ole = ole, Problem = problem ?? other ?? NoPicture, BudgetLength = read,
                    IsPictureAlone = alone && type == StaticMetafile };
                mime = bytes is [0x89, ..] ? "image/png" : "image/bmp";
            }

            var size = isOle || presentation ? null : BitmapSize(bytes!);
            var png = size.HasValue ? TransparentBitmapPreview(bytes!) : null;
            // A smaller preview must not lower the original picture budget.
            string prefix = $"data:{mime};base64,";
            var url = (png == null ? prefix : PngPrefix) + Convert.ToBase64String(png ?? bytes!);
            return new(url, isOle)
            {
                Size = size, TransparentPng = png, StoredMimeType = mime, Ole = ole, IsPictureAlone = alone && type != Guid.Empty && size.HasValue,
                BudgetLength = Math.Max(read, Math.Max(url.Length, prefix.Length + (bytes!.Length + 2) / 3 * 4))
            };
        }
        // Damage inside one object leaves the rest of the report readable.
        catch (Exception ex) when (ex is FileFormatException or IOException or ArgumentException or InvalidOperationException or OverflowException)
        {
            return new(null, isOle) { Ole = ole, Problem = Damaged, BudgetLength = read };
        }
    }

    // A static picture is in this stream. The program behind another object can use the name for its own data,
    // so content that is no picture counts as a problem only for a static one.
    private static (byte[]? Bytes, string? Mime, string? Problem) Contents(Storage storage, int maxSize, Guid type, ref int read)
    {
        if (!storage.TryOpenStream("CONTENTS", out var contents)) return default;
        using (contents)
        {
            string? unknown = type == StaticMetafile ? Metafile : type == NativePicture.StaticDib ? UnknownFormat : null;
            if (contents.Length < 8) return (null, null, unknown == null || contents.Length == 0 ? null : Damaged);
            Span<byte> signature = stackalloc byte[8];
            contents.ReadExactly(signature);
            string? mime = signature switch
            {
                [0x42, 0x4d, ..] => "image/bmp", [0xff, 0xd8, 0xff, ..] => "image/jpeg",
                [0x89, 0x50, 0x4e, 0x47, 13, 10, 26, 10] => "image/png",
                [0x47, 0x49, 0x46, 0x38, 0x37 or 0x39, 0x61, ..] => "image/gif", _ => null
            };
            if (mime is null) return (null, null, unknown);
            if (contents.Length > maxSize) return (null, null, TooLarge);
            var bytes = new byte[(int)contents.Length];
            signature.CopyTo(bytes);
            contents.ReadExactly(bytes.AsSpan(8));
            read += bytes.Length;
            return Check(bytes) is { } problem ? (null, null, problem) : (bytes, mime, null);
        }
    }

    // Reads the header of the picture and none of its pixels.
    internal static string? Check(byte[] bytes)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        if (codec == null) return Damaged;
        return (long)codec.Info.Width * codec.Info.Height > MaxPixels ? TooLarge : null;
    }
}
