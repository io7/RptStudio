using System.Buffers.Binary;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser.Chunks;
using OpenMcdf;

namespace RptStudio.Core;

public sealed record PictureResource(string? DataUrl, bool IsOle)
{
    internal (int Width, int Height, int DpiX, int DpiY)? Size { get; init; }

    internal bool IsStaticBitmap => Size.HasValue;

    // Tag 9 contains the scale of an uncropped picture in thousandths of natural size.
    // Match each saved axis against its saved natural size before updating its scale.
    internal static void Resize(byte[] payload, TslvRecord record, ObjectBounds before, ObjectBounds after,
        (int Width, int Height, int DpiX, int DpiY) size)
    {
        if (record.Schema != 0x0700 || record.Data.Length != 32 ||
            payload[record.StreamOffset] != 0xf8 || record.Data.AsSpan(0, 8).ContainsAnyExcept((byte)0) ||
            record.Data.AsSpan(16).ContainsAnyExcept((byte)0)) return;
        Update(8, before.Width, after.Width, size.Width, size.DpiX);
        Update(12, before.Height, after.Height, size.Height, size.DpiY);
        void Update(int at, int from, int to, int pixels, int dpi)
        {
            int original = record.ReadInt32BE(at);
            if (from == to || from == 0 || Math.Abs((long)original - NativePicture.Scale(from, pixels, dpi)) > 1) return;
            int scale = NativePicture.Scale(to, pixels, dpi);
            BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(record.StreamOffset + 8 + at), scale ^ 0x09090909);
        }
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
            return new($"data:{mime};base64,{Convert.ToBase64String(bytes)}", isOle) { Size = isOle ? null : BitmapSize(bytes) };
        }
    }
}
