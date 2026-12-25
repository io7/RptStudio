using System.Buffers.Binary;
using System.Text;
using OpenMcdf;
using RptStudio.Core;

namespace RptStudio.Tests;

// Invented, inert OLE objects. No archived or public report holds an embedded or linked object that Crystal
// wrote, so the streams follow Microsoft's published layouts: [MS-OLEDS] 2.3.3 (\1Ole), 2.3.4 (\2OlePres000)
// and 2.3.8 (\1CompObj), and [MS-OSHARED] 2.3.7.8 (file moniker). The class belongs to no program.
internal static class OleObjectFixture
{
    internal static readonly Guid LinkClass = new("00000300-0000-0000-c000-000000000046");
    internal static readonly Guid InventedClass = new("82350000-7e57-4b1d-9c0d-000000008235");
    internal const string PlanFile = @"C:\Invented\Site plan.rptstudio-test";
    internal const string ContractFile = @"\\rptstudio.invalid\share\Contract.rptstudio-test";

    // One object of each type, a link with neither a file nor a picture, and an object without a picture.
    internal static byte[] Acceptance() => Create(
        ("Budget", s => Embedded(s, "Invented worksheet", Presentation(8, Dib(40, 20, (216, 31, 40))))),
        ("Plan", s => Linked(s, "Invented drawing", PlanFile, Presentation(3, Metafile(Dib(40, 20, (24, 151, 64)))), icon: true)),
        ("Contract", s => Linked(s, "Invented document", ContractFile, null)),
        ("Worksheet", s => Embedded(s, "Invented worksheet", null)));

    // The placements are the ones that Insert Picture writes. Only the storage behind each one is replaced.
    internal static byte[] Create(params (string Name, Action<Storage> Write)[] objects)
    {
        byte[] report = ReportDocument.CreateBlank();
        byte[] mark = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "PictureMark.png"));
        for (int i = 0; i < objects.Length; i++)
            report = ReportDocument.Open(report).InsertControl(new("", 0, "Picture", objects[i].Name,
                new(360 + i % 2 * 3600, 240 + i / 2 * 1800, 2880, 1440)) { Image = mark });
        using var file = new MemoryStream();
        file.Write(report);
        file.Position = 0;
        using (var root = RootStorage.Open(file, StorageModeFlags.LeaveOpen))
        {
            for (int i = 0; i < objects.Length; i++)
            {
                string name = "Embedding " + (i + 1);
                root.Delete(name);
                objects[i].Write(Child(root, name));
            }
        }
        return file.ToArray();
    }

    internal static void Embedded(Storage storage, string type, byte[]? presentation)
    {
        storage.CLSID = InventedClass;
        Add(storage, "\u0001Ole", new byte[20], b => BinaryPrimitives.WriteInt32LittleEndian(b, 0x02000001));
        Add(storage, "\u0001CompObj", CompObj(InventedClass, type));
        if (presentation != null) Add(storage, "\u0002OlePres000", presentation);
        // Data that only the object's own program would read, in a stream and in a nested storage.
        Add(storage, "Invented data", "Inert test content. No program reads this."u8.ToArray());
        var inner = Child(storage, "Invented parts");
        inner.CLSID = InventedClass;
        Add(Child(inner, "Deeper"), "Part", "Nested inert content"u8.ToArray());
    }

    private static Storage Child(Storage parent, string name)
    {
        var storage = parent.CreateStorage(name);
        // The library can reuse the directory entry of a deleted storage with its class.
        storage.CLSID = Guid.Empty;
        storage.CreationTime = storage.ModifiedTime = DateTime.FromFileTimeUtc(0);
        return storage;
    }

    internal static void Linked(Storage storage, string type, string path, byte[]? presentation, bool icon = false)
    {
        storage.CLSID = LinkClass;
        Add(storage, "\u0001Ole", Link(path));
        Add(storage, "\u0001CompObj", CompObj(LinkClass, type));
        if (presentation != null) Add(storage, "\u0002OlePres000", presentation);
        if (icon) Add(storage, "\u0002OlePres001", Presentation(8, Dib(16, 16, (0, 0, 255)), aspect: 4));
    }

    internal static void Add(Storage storage, string name, byte[] data, Action<byte[]>? edit = null)
    {
        edit?.Invoke(data);
        using var stream = storage.CreateStream(name);
        stream.Write(data);
    }

    internal static byte[] Link(string path)
    {
        byte[] moniker = FileMoniker(path);
        return [..I32(0x02000001), ..I32(1), ..I32(1), ..I32(0), ..I32(0), ..I32(0), ..I32(moniker.Length + 4), ..moniker,
            ..I32(-1), ..InventedClass.ToByteArray(), ..I32(0), ..I32(-1), ..new byte[24]];
    }

    internal static byte[] FileMoniker(string path, bool unicode = true)
    {
        byte[] ansi = [..Encoding.Latin1.GetBytes(path), 0], wide = Encoding.Unicode.GetBytes(path);
        ushort server = path.StartsWith(@"\\", StringComparison.Ordinal) ? (ushort)path.IndexOf('\\', path.IndexOf('\\', 2) + 1) : ushort.MaxValue;
        byte[] tail = unicode ? [..I32(wide.Length + 6), ..I32(wide.Length), 3, 0, ..wide] : I32(0);
        return [..new Guid("00000303-0000-0000-c000-000000000046").ToByteArray(), 0, 0, ..I32(ansi.Length), ..ansi,
            (byte)server, (byte)(server >> 8), 0xad, 0xde, ..new byte[20], ..tail];
    }

    internal static byte[] CompObj(Guid type, string name)
    {
        byte[] ansi = [..Encoding.Latin1.GetBytes(name), 0], wide = Encoding.Unicode.GetBytes(name + "\0");
        return [1, 0, 0xfe, 0xff, 3, 10, 0, 0, 0xff, 0xff, 0xff, 0xff, ..type.ToByteArray(), ..I32(ansi.Length), ..ansi, ..I32(0),
            ..I32(1), 0, ..I32(0x71b239f4), ..I32(wide.Length / 2), ..wide, ..I32(0), ..I32(0)];
    }

    // The aspect is 1 for the content of the object and 4 for its icon.
    // The placements have a scale of 2000, so the extent in 0.01 mm is half of their 2880 x 1440 twips, as Crystal stores it.
    internal static byte[] Presentation(int format, byte[] data, int aspect = 1, int width = 2540, int height = 1270) =>
        [..I32(-1), ..I32(format), ..I32(4), ..I32(aspect), ..I32(-1), ..I32(2), ..I32(0), ..I32(width), ..I32(height), ..I32(data.Length), ..data];

    // A 24-bit bitmap of one color without the 14-byte file header, as a presentation stores it.
    internal static byte[] Dib(int width, int height, (byte Red, byte Green, byte Blue) color)
    {
        int stride = (width * 3 + 3) & ~3;
        byte[] pixels = new byte[stride * height];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                (pixels[y * stride + x * 3], pixels[y * stride + x * 3 + 1], pixels[y * stride + x * 3 + 2]) = (color.Blue, color.Green, color.Red);
        return [..I32(40), ..I32(width), ..I32(height), 1, 0, 24, 0, ..I32(0), ..I32(pixels.Length), ..new byte[16], ..pixels];
    }

    // A Windows metafile that draws one bitmap over its whole window, bottom row last, as Paint makes it.
    internal static byte[] Metafile(byte[] dib, bool device = false)
    {
        byte[] Record(ushort function, params byte[] data) => [..I32(3 + data.Length / 2), ..BitConverter.GetBytes(function), ..data];
        byte[] size = [dib[4], dib[5]], height = [dib[8], dib[9]], up = BitConverter.GetBytes((short)-BitConverter.ToInt16(height));
        byte[] place = [..height, ..size, 0, 0, 0, 0, ..up, ..size, 0, 0, 0, 0];
        byte[] draw = device ? Record(0x0f43, [..I32(0x00cc0020), 0, 0, ..place, ..dib]) : Record(0x0b41, [..I32(0x00cc0020), ..place, ..dib]);
        byte[] body = [..Record(0x0103, 8, 0), ..Record(0x020c, [..up, ..size]), ..Record(0x020b, 0, 0, 0, 0), ..draw, ..Record(0)];
        return [1, 0, 9, 0, 0, 3, ..I32(9 + body.Length / 2), 0, 0, ..I32(draw.Length / 2), 0, 0, ..body];
    }

    internal static byte[] I32(int value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        return bytes;
    }

    // Damages the directory entry of the stream with this name, counted from the first one in the file.
    internal static byte[] ChangeEntry(byte[] file, string name, int nth, Action<byte[], int> edit)
    {
        byte[] wanted = new byte[64], copy = (byte[])file.Clone();
        Encoding.Unicode.GetBytes(name).CopyTo(wanted, 0);
        for (int at = 512; at < copy.Length; at += 128)
        {
            if (!copy.AsSpan(at, 64).SequenceEqual(wanted) || copy[at + 66] != 2 || nth-- > 0) continue;
            edit(copy, at);
            return copy;
        }
        throw new InvalidOperationException("The file has no such entry.");
    }

    // Every entry below one storage with its class, state bits, times and bytes.
    internal static SortedDictionary<string, string> Snapshot(byte[] file, string path)
    {
        using var root = RootStorage.Open(new MemoryStream(file));
        Storage storage = root;
        foreach (string name in path.Split('/')) storage = storage.OpenStorage(name);
        var found = new SortedDictionary<string, string>(StringComparer.Ordinal);
        Walk(storage, ".");
        return found;

        void Walk(Storage from, string at)
        {
            found.Add(at, $"{from.CLSID} {from.StateBits} {from.CreationTime:O} {from.ModifiedTime:O}");
            foreach (var entry in from.EnumerateEntries())
            {
                string name = at + "/" + entry.Name;
                if (entry.Type == EntryType.Storage) { Walk(from.OpenStorage(entry.Name), name); continue; }
                using var stream = from.OpenStream(entry.Name);
                byte[] bytes = new byte[stream.Length];
                stream.ReadExactly(bytes);
                found.Add(name, Convert.ToHexString(bytes));
            }
        }
    }
}
