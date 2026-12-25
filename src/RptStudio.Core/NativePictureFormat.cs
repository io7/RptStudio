using System.Buffers.Binary;
using System.Globalization;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

// Schema-7 graphics place common format, border, picture scale and OLE reference in that order.
// Sparse runs can omit these records. Only materialize a missing record when a user edits it.
internal sealed class NativePictureFormat
{
    internal sealed record Axis(decimal UnscaledTwips, int Scale)
    {
        internal string Percent => (Scale / 10m).ToString("0.#", CultureInfo.InvariantCulture);
        internal int ParsePercent(string value)
        {
            if (!decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal percent) ||
                percent < 0.1m || percent > int.MaxValue / 10m || percent * 10 != decimal.Truncate(percent * 10))
                throw new ArgumentException("Enter a positive scale percentage with at most one decimal place.");
            int scale = (int)(percent * 10);
            _ = Dimension(scale);
            return scale;
        }

        internal int Dimension(int scale)
        {
            decimal twips = decimal.Round(UnscaledTwips * scale / 1000m, 0, MidpointRounding.AwayFromZero);
            if (twips is < 1 or > ushort.MaxValue)
                throw new ArgumentException("Choose a picture scale that gives a size between 1 and 65,535 twips.");
            return (int)twips;
        }

        internal int ScaleFor(int twips) => Math.Max(1, (int)decimal.Round(twips * 1000m / UnscaledTwips, 0, MidpointRounding.AwayFromZero));

        internal bool Matches(int twips) => Scale > 0 && twips > 0 &&
            (Math.Abs(UnscaledTwips * Scale / 1000m - twips) <= 0.5m || Math.Abs((long)ScaleFor(twips) - Scale) <= 1);
    }

    internal Axis? Width { get; }
    internal Axis? Height { get; }
    private readonly TslvRecord? record;
    private readonly int offset;
    private readonly byte[] data;

    private NativePictureFormat(TslvRecord? record, int offset, byte[] data, Axis width, Axis height, ObjectBounds bounds)
    {
        this.record = record;
        this.offset = offset;
        this.data = data;
        Width = width.Matches(bounds.Width) ? width : null;
        Height = height.Matches(bounds.Height) ? height : null;
    }

    internal static int? InsertAt(ReportDefinitionPart part, ControlRecord control, int tag)
    {
        if (control.Kind is not ("Picture" or "BLOB field") || part.Records[control.Start].Schema != 0x0700) return null;
        static int Order(int type) => type switch { 253 => 0, 237 => 1, 9 => 2, 189 => 3, _ => -1 };
        int previous = -1, at = part.Records[control.End].StreamOffset;
        for (int i = control.Start + 2; i < control.End; i++)
        {
            var r = part.Records[i];
            int order = Order(r.Tag);
            if (order <= previous || r.Tag == tag || r.Schema != 0x0700) return null;
            if (order > Order(tag)) at = Math.Min(at, r.StreamOffset);
            previous = order;
        }
        return at;
    }

    internal static NativePictureFormat? Read(ReportDefinitionPart part, ControlRecord control)
    {
        var natural = control.DatabasePicture is { Width: > 0, Height: > 0 } blob ? (blob.Width, blob.Height, DpiX: 1440, DpiY: 1440)
            : control.Embedding is int index ? part.Pictures.GetValueOrDefault(index)?.Size : null;
        if (natural is not { } n) return null;
        if (!FindScale(part, control, out var rec)) return null;
        int? at = rec?.StreamOffset ?? InsertAt(part, control, 9);
        if (at == null) return null;
        byte[] bytes = rec?.Data ?? new byte[32];
        Axis MakeAxis(int pixels, int dpi, int twips, int start)
        {
            int scale = rec == null ? NativePicture.Scale(twips, pixels, dpi) : rec.ReadInt32BE(start);
            if (rec == null) BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(start), scale);
            return new(1440m * pixels / dpi, scale);
        }
        return new(rec, at.Value, bytes, MakeAxis(n.Width, n.DpiX, control.Bounds.Width, 8),
            MakeAxis(n.Height, n.DpiY, control.Bounds.Height, 12), control.Bounds);
    }

    // False for a record that this class does not understand. A picture without the record is fine.
    private static bool FindScale(ReportDefinitionPart part, ControlRecord control, out TslvRecord? rec)
    {
        var records = part.Records.Skip(control.Start + 2).Take(control.End - control.Start - 2).Where(r => r.Tag == 9).Take(2).ToArray();
        rec = records.FirstOrDefault();
        return records.Length <= 1 && (rec == null || rec.Schema == 0x0700 && rec.Data.Length == 32 &&
            part.Payload[rec.StreamOffset] == 0xf8 && !rec.Data.AsSpan(0, 8).ContainsAnyExcept((byte)0) &&
            !rec.Data.AsSpan(16).ContainsAnyExcept((byte)0));
    }

    // The scale of an OLE object is its size divided by the extent of the presentation that it shows. Crystal cuts some scales
    // off where it rounds others. That difference stays, so a return to a size returns its scale. When no stored extent fits,
    // the scale follows the size in proportion. A return can then be a few units off, because each scale is rounded.
    internal static void ResizeObject(ReportDefinitionPart part, ControlRecord control, byte[] payload, ObjectBounds after)
    {
        if (control.Embedding is not int slot || part.Pictures.GetValueOrDefault(slot)?.IsOle != true ||
            !FindScale(part, control, out var rec) || rec == null) return;
        var (before, scale) = (control.Bounds, (Width: rec.ReadInt32BE(8), Height: rec.ReadInt32BE(12)));
        var shown = Shown(scale, before);
        var resized = (Width: Resized(scale.Width, shown?.Width, before.Width, after.Width, keep: true), Height: Resized(scale.Height, shown?.Height, before.Height, after.Height, keep: true));
        // At a small size, a scale that was cut off can fit another presentation better. A return would follow that one, so both are rounded.
        if (shown != null && Shown(resized, after) is { } other && !ReferenceEquals(other, shown))
            resized = (Resized(scale.Width, shown.Width, before.Width, after.Width, keep: false), Resized(scale.Height, shown.Height, before.Height, after.Height, keep: false));
        Write(8, resized.Width);
        Write(12, resized.Height);

        // More than one can be within a unit. The nearest is the one that is shown.
        NativeOleObject.Extent? Shown((int Width, int Height) scale, ObjectBounds size)
        {
            NativeOleObject.Extent? nearest = null;
            for (var (extent, best) = (part.Pictures[slot].Ole?.Extents, decimal.MaxValue); extent != null; extent = extent.Next)
            {
                var (width, height) = (Along(extent.Width, scale.Width), Along(extent.Height, scale.Height));
                if (!width.Matches(size.Width) || !height.Matches(size.Height)) continue;
                decimal off = Off(width, size.Width) + Off(height, size.Height);
                if (off < best) (nearest, best) = (extent, off);
            }
            return nearest;
        }
        static Axis Along(int extent, int scale) => new(extent * 1440m / 2540, scale); // In 0.01 mm
        static int Limited(decimal scale) => (int)Math.Clamp(scale, 1, int.MaxValue);
        static decimal Off(Axis axis, int twips) => Math.Abs(twips * 1000m / axis.UnscaledTwips - axis.Scale);
        static int Resized(int scale, int? extent, int previous, int next, bool keep)
        {
            if (scale <= 0 || previous <= 0 || next <= 0 || next == previous && keep) return scale;
            if (extent is not int length) return Limited(decimal.Round((decimal)scale * next / previous, 0, MidpointRounding.AwayFromZero));
            var natural = Along(length, scale);
            if (!keep) return natural.ScaleFor(next);
            decimal off = (decimal)scale - natural.ScaleFor(previous);
            int changed = Limited(natural.ScaleFor(next) + off);
            // A small object can be two units off. Where that no longer fits the extent, one unit does.
            return (natural with { Scale = changed }).Matches(next) ? changed : Limited(natural.ScaleFor(next) + Math.Sign(off));
        }
        void Write(int at, int scale)
        {
            if (scale != rec.ReadInt32BE(at)) BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(rec.StreamOffset + 8 + at), scale ^ 0x09090909);
        }
    }

    internal void Resize(byte[] payload, ObjectBounds before, ObjectBounds after)
    {
        if (record == null) return;
        void ResizeAxis(Axis? axis, int at, int previous, int next)
        {
            if (axis != null && next != previous)
                BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(offset + 8 + at), axis.ScaleFor(next) ^ 0x09090909);
        }
        ResizeAxis(Width, 8, before.Width, after.Width);
        ResizeAxis(Height, 12, before.Height, after.Height);
    }

    internal byte[] WithScale(ReportDefinitionPart part, ControlRecord control, int? width, int? height)
    {
        var bytes = (byte[])part.Payload.Clone();
        var bounds = control.Bounds;
        var scales = (byte[])data.Clone();
        if (width is int x && Width != null)
        {
            bounds = bounds with { Width = Width.Dimension(x) };
            BinaryPrimitives.WriteInt32BigEndian(scales.AsSpan(8), x);
        }
        if (height is int y && Height != null)
        {
            bounds = bounds with { Height = Height.Dimension(y) };
            BinaryPrimitives.WriteInt32BigEndian(scales.AsSpan(12), y);
        }
        control.SetBounds(bytes, part.Records[control.Start], bounds);
        int end = offset + (record == null ? 0 : 8 + data.Length);
        byte[] payload = [..bytes.AsSpan(0, offset), ..NativeControlWriter.Frame(9, scales), ..bytes.AsSpan(end)];
        return ContentsCodec.Encode(payload, part.Envelope);
    }
}
