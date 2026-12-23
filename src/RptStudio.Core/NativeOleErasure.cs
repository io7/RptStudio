using OpenMcdf;

namespace RptStudio.Core;

// Deleting a storage only frees its sectors. The document in an OLE object that the user removes must not stay
// in the file, so its streams are overwritten first.
internal static class NativeOleErasure
{
    /// <summary>
    /// False when the object is no OLE object, has another placement, or is damaged in a way that makes it unsafe to
    /// overwrite. The placement can still go. The data then stays in the file, without a reference to it.
    /// </summary>
    internal static bool IsSafe(ReportDefinitionPart part, int slot, Func<Action<RootStorage>, byte[]> writeCopy)
    {
        if (part.Pictures.GetValueOrDefault(slot)?.IsOle != true || !NativePicture.IsLastReference(part, slot)) return false;
        string[] path = [.. part.Scope.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(s => "Subdocument " + s), Name(slot)];
        try
        {
            // Damage can give two objects the same sectors. Try it on a copy, and see that everything else is as before.
            byte[] before = writeCopy(_ => { });
            byte[] after = writeCopy(root => Overwrite(path.Aggregate((Storage)root, (storage, name) => storage.OpenStorage(name))));
            return OthersAreEqual(before, after, string.Join('/', path));
        }
        catch (Exception ex) when (ex is InvalidDataException or FileFormatException or IOException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    internal static void Remove(Storage parent, int slot)
    {
        var storage = parent.OpenStorage(Name(slot));
        // The library deletes nested storages with recursion. When they nest too deep for that, the overwritten object stays.
        if (Overwrite(storage)) parent.Delete(Name(slot));
    }

    private static string Name(int slot) => FormattableString.Invariant($"Embedding {slot}");

    private static bool Overwrite(Storage removed)
    {
        int depth = NativeSubreport.CheckStorage(removed, MaxDepth);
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
        return depth <= NativeSubreport.MaxStorageDepth;
    }

    private const int MaxDepth = 4096;

    private static bool OthersAreEqual(byte[] before, byte[] after, string removed)
    {
        using var first = RootStorage.Open(new MemoryStream(before, writable: false));
        using var second = RootStorage.Open(new MemoryStream(after, writable: false));
        NativeSubreport.CheckStorage(first, MaxDepth);
        var pending = new Stack<(Storage First, Storage Second, string Path)>([(first, second, "")]);
        while (pending.TryPop(out var item))
        {
            foreach (var entry in item.First.EnumerateEntries())
            {
                string path = item.Path + entry.Name;
                if (path == removed) continue;
                if (entry.Type == EntryType.Storage)
                    pending.Push((item.First.OpenStorage(entry.Name), item.Second.OpenStorage(entry.Name), path + "/"));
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
