using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using OpenMcdf;
using SkiaSharp;

namespace RptStudio.Core;

// What an "Embedding N" storage says about its own object. The storage is untrusted input that another
// program wrote. RptStudio copies a few named fields of it, with a limit on each, and shows them as text.
// It never starts a program, loads the object's class, opens the linked file or looks inside nested storages.
//
// Layouts: [MS-OLEDS] 2.3.3 (\1Ole), 2.3.4 (\2OlePres000) and 2.3.8 (\1CompObj), and [MS-OSHARED] 2.3.7.3,
// 2.3.7.5 and 2.3.7.8 for the monikers that name a linked file. Linked objects that Crystal 10.2 and 14.0 stored match them.
internal sealed record NativeOleObject(bool Linked, string? Type, string? Source)
{
    private const int MaxLinkStream = 256 * 1024, MaxTypeStream = 4096, MaxPath = 32767, MaxShown = 260;
    private const int MaxPresentations = 8, MaxMonikers = 8;
    private const int Content = 1, Thumbnail = 2, Icon = 4, Printed = 8; // Aspects
    // The offsets in a target device and the two sizes of its printer setup have 16 bits each, so a real one is smaller.
    private const int MaxSkipped = 256 * 1024;
    private static readonly Guid StandardLink = new("00000300-0000-0000-c000-000000000046");
    private static readonly Guid FileMoniker = new("00000303-0000-0000-c000-000000000046");
    private static readonly Guid ItemMoniker = new("00000304-0000-0000-c000-000000000046");
    private static readonly Guid CompositeMoniker = new("00000309-0000-0000-c000-000000000046");

    /// <summary>The natural sizes that the stored presentations name, in 0.01 mm. A placement shows one of them.</summary>
    internal Extent? Extents { get; private init; }
    internal sealed record Extent(int Width, int Height, Extent? Next);

    internal static NativeOleObject Read(Storage storage, Guid type, ref int read)
    {
        var link = new Cursor(Load(storage, "\u0001Ole", MaxLinkStream, ref read));
        bool valid = link.Int32() == 0x02000001;
        bool linked = valid && (link.Int32() & 1) != 0 || type == StandardLink;
        string? source = null;
        if (linked && valid)
        {
            link.Take(8); // Update option and a reserved field
            Moniker(ref link); // Reserved, to be ignored
            string? relative = Moniker(ref link);
            source = Moniker(ref link) ?? relative;
        }
        return new(linked, Shown(UserType(Load(storage, "\u0001CompObj", MaxTypeStream, ref read))), Shown(source)) { Extents = ReadExtents(storage) };
    }

    private static Extent? ReadExtents(Storage storage)
    {
        // The start of a stream does not count against the picture budget, as in Presentation.
        Extent? extents = null;
        for (int i = MaxPresentations - 1; i >= 0; i--)
        {
            try
            {
                if (!storage.TryOpenStream(PresentationName(i), out var stream)) continue;
                byte[] start;
                using (stream) start = Start(stream);
                var data = new Cursor(start);
                if (Header(ref data, out _) == null) continue;
                data.Take(12); // Index, flags and a reserved field
                var (width, height) = (data.Int32(), data.Int32());
                if (!data.Failed && width > 0 && height > 0) extents = new(width, height, extents);
            }
            // Only a new size needs these. The picture itself can be in another stream.
            catch (Exception ex) when (ex is FileFormatException or IOException or ArgumentException or InvalidOperationException or OverflowException) { }
        }
        return extents;
    }

    private static string PresentationName(int index) => FormattableString.Invariant($"\u0002OlePres{index:000}");

    // The fields of a presentation up to its extent, without the name of its format and its target device. The device can hold
    // a whole printer setup of several kilobytes, so both are passed over and not read. Empty when the fields are cut off.
    private static byte[] Start(CfbStream stream)
    {
        var start = new byte[36];
        if (!Read(0, 4)) return [];
        int marker = Int32(0);
        if (marker == 0) return start[..4];
        if (marker is -1 or -2)
        {
            if (!Read(4, 4)) return [];
        }
        else
        {
            if (!Skip(marker)) return [];
            BinaryPrimitives.WriteInt32LittleEndian(start, -1);
        }
        if (!Read(8, 4) || !Skip(Int32(8) - 4L)) return [];
        BinaryPrimitives.WriteInt32LittleEndian(start.AsSpan(8), 4);
        return Read(12, 24) ? start : []; // Aspect, index, flags, a reserved field and the extent

        int Int32(int at) => BinaryPrimitives.ReadInt32LittleEndian(start.AsSpan(at));
        bool Read(int at, int length)
        {
            if (length > stream.Length - stream.Position) return false;
            stream.ReadExactly(start.AsSpan(at, length));
            return true;
        }
        bool Skip(long length)
        {
            if (length is < 0 or > MaxSkipped || length >= stream.Length - stream.Position) return false;
            stream.Position += length;
            return true;
        }
    }

    // Reads up to the aspect of a presentation, which is null for a cache entry without a picture.
    private static int? Header(ref Cursor data, out int format)
    {
        int marker = data.Int32();
        format = marker is -1 or -2 ? data.Int32() : 0;
        if (marker is not (-1 or -2)) data.Take(marker);
        if (marker == 0 && !data.Failed) return null;
        // The size of the target device counts its own four bytes.
        data.Take(data.Int32() - 4);
        return data.Int32();
    }

    /// <summary>
    /// The first stored presentation that the editors and the PDF can draw, as a complete BMP file, or as a PNG file when
    /// it needs a canvas for placement. An object can store
    /// its content, an icon and a thumbnail. The first one says which of them it shows, so another kind never stands in.
    /// </summary>
    internal static byte[]? Presentation(Storage storage, int maxSize, ref int read, out string? problem)
    {
        problem = null;
        int? shown = null;
        for (int i = 0; i < MaxPresentations; i++)
        {
            if (!storage.TryOpenStream(PresentationName(i), out var stream)) continue;
            byte[] bytes;
            bool tooLarge = stream.Length > maxSize - read;
            using (stream)
            {
                if (tooLarge) bytes = Start(stream); // Enough for the aspect
                else
                {
                    bytes = new byte[(int)stream.Length];
                    stream.ReadExactly(bytes);
                    read += bytes.Length;
                }
            }
            var data = new Cursor(bytes);
            if (Header(ref data, out int format) is not { } aspect) continue;
            if (data.Failed || aspect is not (Content or Thumbnail or Icon or Printed)) aspect = Content;
            shown ??= aspect;
            if (aspect != shown) continue;
            if (tooLarge) { problem ??= PictureResource.TooLarge; continue; }
            data.Take(20); // Index, flags, a reserved field and the extent
            var picture = data.Take(data.Int32());
            if (data.Failed || picture.Length == 0) { problem ??= PictureResource.Damaged; continue; }
            var (bitmap, wrong) = Draw(format, picture, read);
            problem ??= wrong;
            if (bitmap == null) continue;
            problem = null;
            return bitmap;
        }
        return null;
    }

    // The bytes that were read for the object so far count against the picture budget, whether it gets a picture or not.
    private static (byte[]? Bitmap, string? Problem) Draw(int format, ReadOnlySpan<byte> picture, int read)
    {
        const int metafile = 3, dib = 8, enhancedMetafile = 14; // Clipboard formats
        if (format == metafile)
        {
            var placed = Bitmaps(picture, out int width, out int height);
            // Windows can still print a metafile that is refused here, so the problem stays the same whatever the reason.
            if (placed.Count == 0) return (null, PictureResource.Metafile);
            var first = placed[0];
            if (placed.Count > 1 || (first.Width, first.Height) != (width, height))
            {
                // For a lone inset bitmap require one window unit per source pixel on both axes.
                if (placed.Count == 1 && (first.Width, first.Height) != (first.Columns, first.Rows))
                    return (null, PictureResource.Metafile);
                return Compose(picture, placed, width, height, read) is { } composed ? (composed, null) : (null, PictureResource.Metafile);
            }
            picture = picture.Slice(first.Start, first.Length);
        }
        else if (format != dib) return (null, format == enhancedMetafile ? PictureResource.Metafile : PictureResource.UnknownFormat);
        if (Bitmap(picture) is not { } bitmap) return (null, PictureResource.Damaged);
        string? wrong = PictureResource.Check(bitmap);
        return wrong == null ? (bitmap, null) : (null, wrong);
    }

    // A bitmap in a metafile: where its bytes are, its place from the top left corner of the window, and its size in pixels.
    private readonly record struct PlacedBitmap(int Start, int Length, int X, int Y, int Width, int Height, int Columns, int Rows);

    // An object made from pictures stores a metafile that only draws them, with the records META_DIBSTRETCHBLT
    // or META_STRETCHDIB of [MS-WMF]. Empty when the metafile draws anything else, a part of a picture, or outside its window.
    private static List<PlacedBitmap> Bitmaps(ReadOnlySpan<byte> metafile, out int windowWidth, out int windowHeight)
    {
        var data = new Cursor(metafile);
        data.Take(18); // The header: type, sizes, version and object count
        var found = new List<PlacedBitmap>();
        int left = 0, top = 0, right = 0, down = 0; // The origin and the signed extent of the window
        bool fitted = true;
        windowWidth = windowHeight = 0;
        while (true)
        {
            long words = (uint)data.Int32();
            int function = data.UInt16();
            if (function == 0 && !data.Failed) return found;
            if (words is < 3 or > int.MaxValue / 2) return [];
            var record = new Cursor(data.Take((int)(words - 3) * 2));
            if (data.Failed) return [];
            switch (function)
            {
                // The mapping mode that fits the window to the object. Another one matters only to what is drawn after it.
                case 0x0103:
                    if (record.UInt16() != 8) fitted = false;
                    if (!fitted && found.Count == 0) return [];
                    break;
                case 0x0107 or 0x0106 or 0x0104 or 0x0102 or 0x0201 or 0x0209: break; // Other modes and colors
                case 0x020b when found.Count == 0: (top, left) = (record.Int16(), record.Int16()); break;
                case 0x020c when found.Count == 0:
                    (down, right) = (record.Int16(), record.Int16());
                    (windowWidth, windowHeight) = (Math.Abs(right), Math.Abs(down));
                    break;
                case 0x0b41 or 0x0f43 when fitted && right != 0 && down != 0:
                    if (record.Int32() != 0x00cc0020 || function == 0x0f43 && record.UInt16() != 0) return []; // Copy the source, RGB colors
                    int rows = record.UInt16(), columns = record.UInt16(), from = record.Int32();
                    // An extent below zero turns an axis around. A picture that is the same way up has the same sign.
                    int height = record.Int16() * Math.Sign(down), width = record.Int16() * Math.Sign(right);
                    int y = (record.Int16() - top) * Math.Sign(down), x = (record.Int16() - left) * Math.Sign(right);
                    var dib = record.Rest;
                    if (from != 0 || dib.Length < 40 || width < 1 || height < 1 || x < 0 || y < 0 || x + width > windowWidth || y + height > windowHeight ||
                        BinaryPrimitives.ReadInt32LittleEndian(dib[4..]) != columns ||
                        Math.Abs((long)BinaryPrimitives.ReadInt32LittleEndian(dib[8..])) != rows) return [];
                    found.Add(new(metafile.Length - data.Rest.Length - dib.Length, dib.Length, x, y, width, height, columns, rows));
                    break;
                default: return [];
            }
            if (record.Failed) return [];
        }
    }

    // Opening a report draws these, so the limit is lower than for a picture that is only passed on.
    // An A4 page at 300 dpi has 9 million pixels.
    private const int MaxComposed = 16 * 1024 * 1024;

    // Draws the bitmaps in their stored order, as a PNG file that is transparent where the metafile draws nothing. The result has
    // the smallest grid on which each stored pixel covers a whole number of pixels, so that nothing is resampled or moved.
    // Null when that grid is too large, a bitmap is damaged, compressed or translucent, or the data URL is longer than the budget.
    private static byte[]? Compose(ReadOnlySpan<byte> metafile, List<PlacedBitmap> placed, int windowWidth, int windowHeight, int budget)
    {
        // No stored bitmap has more than eight pixels in a byte. A few bytes cannot ask for a large picture here either.
        long limit = Math.Min(MaxComposed, 8L * metafile.Length), width = 1, height = 1, drawn = 0;
        foreach (var item in placed)
        {
            if (item.Columns == 0 || item.Rows == 0) return null;
            width = Grid(width, windowWidth, item.X, item.Width, item.Columns);
            height = Grid(height, windowHeight, item.Y, item.Height, item.Rows);
        }
        if (width > limit || height > limit / width) return null;
        foreach (var item in placed) drawn += width * item.Width / windowWidth * (height * item.Height / windowHeight);
        if (drawn > limit) return null;

        using var canvas = new SKBitmap();
        if (!canvas.TryAllocPixels(new SKImageInfo((int)width, (int)height, SKColorType.Bgra8888, SKAlphaType.Premul))) return null;
        canvas.Erase(SKColors.Transparent);
        var target = MemoryMarshal.Cast<byte, uint>(canvas.GetPixelSpan());
        foreach (var item in placed)
        {
            var dib = metafile.Slice(item.Start, item.Length);
            if (BinaryPrimitives.ReadInt32LittleEndian(dib[16..]) is not (0 or 3) || Bitmap(dib) is not { } file) return null;
            using var data = SKData.CreateCopy(file);
            using var codec = SKCodec.Create(data);
            if (codec == null || codec.Info.AlphaType != SKAlphaType.Opaque || codec.Info.Width != item.Columns || codec.Info.Height != item.Rows) return null;
            using var pixels = new SKBitmap();
            if (!pixels.TryAllocPixels(new SKImageInfo(item.Columns, item.Rows, SKColorType.Bgra8888, SKAlphaType.Opaque)) ||
                codec.GetPixels(pixels.Info, pixels.GetPixels()) != SKCodecResult.Success) return null;
            var source = MemoryMarshal.Cast<byte, uint>(pixels.GetPixelSpan());
            int left = (int)(width * item.X / windowWidth), top = (int)(height * item.Y / windowHeight);
            int across = (int)(width * item.Width / windowWidth) / item.Columns, down = (int)(height * item.Height / windowHeight) / item.Rows;
            for (int y = 0; y < item.Rows * down; y++)
            {
                var from = source.Slice(y / down * item.Columns, item.Columns);
                var to = target.Slice((top + y) * (int)width + left, item.Columns * across);
                for (int x = 0; x < to.Length; x++) to[x] = from[x / across];
            }
        }
        using var png = canvas.Encode(SKEncodedImageFormat.Png, 100);
        // The pictures of a report share one budget, and it counts the data URL. A composed picture that costs no more than
        // the bytes that were read for it leaves the other pictures what they had without it.
        if (png == null || PictureResource.PngUrlLength(png.Size) > budget) return null;
        byte[] composed = png.ToArray();
        return PictureResource.Check(composed) == null ? composed : null;
    }

    // The smallest multiple of a size in pixels that puts the start of a bitmap between two pixels and gives each of
    // its own pixels a whole number of them. A size that is over the limit stays over it.
    private static long Grid(long size, int window, int start, int length, int pixels)
    {
        long stored = (long)pixels * window;
        return Common(Common(size, window / Divisor(window, start)), stored / Divisor(stored, length));

        static long Common(long a, long b) => Math.Min(a / Divisor(a, b) * b, MaxComposed + 1);
        static long Divisor(long a, long b)
        {
            while (b != 0) (a, b) = (b, a % b);
            return a;
        }
    }

    // A stored bitmap has no file header. Add the one that its own fields describe.
    private static byte[]? Bitmap(ReadOnlySpan<byte> dib)
    {
        if (dib.Length < 40) return null;
        int header = BinaryPrimitives.ReadInt32LittleEndian(dib), compression = BinaryPrimitives.ReadInt32LittleEndian(dib[16..]);
        int width = BinaryPrimitives.ReadInt32LittleEndian(dib[4..]), rows = BinaryPrimitives.ReadInt32LittleEndian(dib[8..]);
        int bits = BinaryPrimitives.ReadUInt16LittleEndian(dib[14..]), used = BinaryPrimitives.ReadInt32LittleEndian(dib[32..]);
        if (header is < 40 or > 124 || header > dib.Length || width < 1 || rows is 0 or int.MinValue ||
            bits is not (1 or 4 or 8 or 16 or 24 or 32) || used is < 0 or > 256 || compression is < 0 or > 3) return null;
        int colors = used == 0 && bits <= 8 ? 1 << bits : used;
        int start = header + colors * 4 + (compression == 3 && header == 40 ? 12 : 0);
        long length = compression is 0 or 3 ? (((long)width * bits + 31) / 32 * 4) * Math.Abs((long)rows) : 1;
        if (length > dib.Length - start) return null;
        byte[] file = new byte[14 + dib.Length];
        "BM"u8.CopyTo(file);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(2), file.Length);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(10), 14 + start);
        dib.CopyTo(file.AsSpan(14));
        return file;
    }

    // No stored report shows an embedded object. The two linked ones hold data of the Windows shell in their link that
    // is not documented. RptStudio writes neither until every part of a stored one is understood.
    internal static string InsertRefusal(string kind) => $"RptStudio cannot insert {(kind == LinkedKind ? "a linked" : "an embedded")} OLE object. " +
        "It does not know every part of how Crystal stores one. Insert a picture of the object instead.";
    internal const string EmbeddedKind = "Embedded OLE object", LinkedKind = "Linked OLE object";

    private static byte[] Load(Storage storage, string name, int limit, ref int read)
    {
        if (!storage.TryOpenStream(name, out var stream)) return [];
        using (stream)
        {
            var bytes = new byte[(int)Math.Min(stream.Length, limit)];
            read += bytes.Length;
            stream.ReadExactly(bytes);
            return bytes;
        }
    }

    // Each moniker has a size that counts its own four bytes. Zero means that there is none.
    private static string? Moniker(ref Cursor data)
    {
        int size = data.Int32();
        if (size == 0) return null;
        var moniker = new Cursor(data.Take(size - 4));
        var type = moniker.Guid();
        if (type != CompositeMoniker) return Part(type, ref moniker);
        // A range in a workbook, for example: the file and then the item in it. The parts are not nested further.
        int count = moniker.Int32();
        if (count is < 1 or > MaxMonikers) return null;
        var parts = new List<string>();
        for (int i = 0; i < count; i++)
        {
            if (Part(moniker.Guid(), ref moniker) is not { } part) break;
            parts.Add(part);
        }
        return parts.Count == 0 ? null : string.Concat(parts);
    }

    private static string? Part(Guid type, ref Cursor data)
    {
        if (type == ItemMoniker)
        {
            string delimiter = Ansi(data.Take(data.Int32())), item = Ansi(data.Take(data.Int32()));
            return data.Failed ? null : delimiter + item;
        }
        if (type != FileMoniker) return null;
        int parents = data.UInt16(), length = data.Int32();
        if (length > MaxPath) return null;
        string path = Ansi(data.Take(length));
        data.Take(24); // Server length, version and reserved fields
        if (data.Failed) return null;
        // A Unicode path can follow, and data of the Windows shell with another key.
        var name = new Cursor(data.Take(data.Int32()));
        int bytes = name.Int32();
        bool isPath = name.UInt16() == 3;
        var text = name.Take(bytes);
        if (isPath && text.Length > 0) path = Encoding.Unicode.GetString(text);
        if (path.Length == 0) return null;
        // [MS-OSHARED] says that the path starts with its parent folders. Two stored reports have only their number.
        const string parent = @"..\";
        bool whole = path[0] == '\\' || path.IndexOf(':') == 1 || path.Contains("://") || path.StartsWith(parent, StringComparison.Ordinal);
        return whole ? path : string.Concat(Enumerable.Repeat(parent, Math.Min(parents, MaxShown))) + path;
    }

    private static string? UserType(byte[] stream)
    {
        var data = new Cursor(stream);
        data.Take(28);
        string ansi = Ansi(data.Take(data.Int32()));
        if (data.Failed) return null;
        int marker = data.Int32();
        data.Take(marker is -1 or -2 ? 4 : marker);
        data.Take(data.Int32()); // Program identifier
        if (data.Int32() != 0x71b239f4) return ansi;
        int characters = data.Int32();
        var wide = characters is > 0 and <= MaxTypeStream ? data.Take(characters * 2) : [];
        return data.Failed || wide.Length == 0 ? ansi : Encoding.Unicode.GetString(wide);
    }

    private static string Ansi(ReadOnlySpan<byte> text)
    {
        int end = text.IndexOf((byte)0);
        return Encoding.Latin1.GetString(end < 0 ? text : text[..end]);
    }

    // The text goes into dialogs and warnings. Control and direction characters could disguise a path.
    private static string? Shown(string? text)
    {
        if (text == null) return null;
        var clean = new StringBuilder();
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value == 0) break;
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or
                UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) continue;
            if (clean.Length >= MaxShown) { clean.Append('…'); break; }
            clean.Append(rune);
        }
        return clean.Length == 0 ? null : clean.ToString();
    }

    // Every read is checked against what is left. After the first bad length nothing more is read.
    private ref struct Cursor(ReadOnlySpan<byte> bytes)
    {
        private ReadOnlySpan<byte> rest = bytes;
        internal bool Failed { get; private set; }
        internal readonly ReadOnlySpan<byte> Rest => rest;

        internal ReadOnlySpan<byte> Take(int length)
        {
            if (Failed || length < 0 || length > rest.Length)
            {
                Failed = true;
                rest = [];
                return [];
            }
            var taken = rest[..length];
            rest = rest[length..];
            return taken;
        }

        internal int Int32() => Take(4) is { Length: 4 } bytes ? BinaryPrimitives.ReadInt32LittleEndian(bytes) : 0;
        internal int UInt16() => Take(2) is { Length: 2 } bytes ? BinaryPrimitives.ReadUInt16LittleEndian(bytes) : 0;
        internal int Int16() => (short)UInt16();
        internal Guid Guid() =>Take(16) is { Length: 16 } bytes ? new Guid(bytes) : default;
    }
}
