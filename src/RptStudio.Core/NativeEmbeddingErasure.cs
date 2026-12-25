using OpenMcdf;

namespace RptStudio.Core;

// The picture or the document in an object that the user removes must not stay in the file. Deleting its storage would
// only free the sectors, and in a damaged file another object can use them too. So the streams are overwritten with
// zeros. The storage of a picture then goes. That of an OLE object stays without a reference to it.
internal static class NativeEmbeddingErasure
{
    /// <summary>
    /// False when the storage has unknown content, when the object has another placement, or when damage makes it unsafe
    /// to overwrite. The placement can still go. The data then stays in the file.
    /// </summary>
    internal static bool IsSafe(ReportDefinitionPart part, int slot, Func<Action<RootStorage>, byte[]> writeCopy)
    {
        if (part.Pictures.GetValueOrDefault(slot) is not { } resource || !resource.IsOle && !resource.IsPictureAlone ||
            !NativePicture.IsLastReference(part, slot)) return false;
        string[] path = [.. part.Scope.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(s => "Subdocument " + s), Name(slot)];
        try
        {
            // Damage can give two objects the same sectors. Try it on a copy, and see that everything else is as before.
            byte[] before = writeCopy(_ => { });
            byte[] after = writeCopy(root => Erase(path[..^1].Aggregate((Storage)root, (storage, name) => storage.OpenStorage(name)), part, slot, trial: true));
            return OthersAreEqual(before, after, path);
        }
        catch (Exception ex) when (ex is InvalidDataException or FileFormatException or IOException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private static string Name(int slot) => FormattableString.Invariant($"Embedding {slot}");

    internal static void Erase(Storage parent, ReportDefinitionPart part, int slot, bool trial = false)
    {
        // A later change can use the sectors of a deleted storage again. So the trial changes every byte, to find
        // another object in the same sectors also when they hold only zeros.
        bool delete = part.Pictures[slot].IsPictureAlone;
        Overwrite(parent, slot, invert: trial && delete);
        if (delete) parent.Delete(Name(slot));
    }

    private static void Overwrite(Storage parent, int slot, bool invert)
    {
        var removed = parent.OpenStorage(Name(slot));
        NativeSubreport.CheckStorage(removed, MaxDepth);
        var pending = new Stack<Storage>([removed]);
        byte[] block = new byte[65536];
        while (pending.TryPop(out var storage))
        {
            foreach (var entry in storage.EnumerateEntries())
            {
                if (entry.Type == EntryType.Storage) { pending.Push(storage.OpenStorage(entry.Name)); continue; }
                using var stream = storage.OpenStream(entry.Name);
                for (long left = stream.Length; left > 0; left -= block.Length)
                {
                    int count = (int)Math.Min(left, block.Length);
                    if (invert)
                    {
                        stream.ReadExactly(block, 0, count);
                        stream.Position -= count;
                        for (int i = 0; i < count; i++) block[i] ^= 0xff;
                    }
                    stream.Write(block, 0, count);
                }
            }
        }
    }

    private const int MaxDepth = 4096;

    private static bool OthersAreEqual(byte[] before, byte[] after, string[] removed)
    {
        using var first = RootStorage.Open(new MemoryStream(before, writable: false));
        using var second = RootStorage.Open(new MemoryStream(after, writable: false));
        NativeSubreport.CheckStorage(first, MaxDepth);
        // Each storage has the number of names on the way to the removed one that lead to it, or -1.
        var pending = new Stack<(Storage First, Storage Second, int Matched)>([(first, second, 0)]);
        while (pending.TryPop(out var item))
        {
            foreach (var entry in item.First.EnumerateEntries())
            {
                if (entry.Type == EntryType.Storage)
                {
                    // Names in a compound file do not depend on case.
                    int matched = item.Matched >= 0 && entry.Name.Equals(removed[item.Matched], StringComparison.OrdinalIgnoreCase) ? item.Matched + 1 : -1;
                    if (matched < removed.Length)
                        pending.Push((item.First.OpenStorage(entry.Name), item.Second.OpenStorage(entry.Name), matched));
                }
                else if (!Read(item.First, entry.Name).AsSpan().SequenceEqual(Read(item.Second, entry.Name))) return false;
            }
        }
        return true;
    }

    private static byte[] Read(Storage storage, string name)
    {
        using var stream = storage.OpenStream(name);
        if (stream.Length > ReportDocument.MaxFileSize) throw new InvalidDataException("A stream is longer than the report.");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }
}
