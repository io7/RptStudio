// Based on the pinned Majorsilence.Crystal parser. Copyright (c) 2026 Peter Gill, MIT.
// A stream that claims to be longer than its file is refused before memory is set aside for it.
using Majorsilence.Crystal.Parser.Sections;
using OpenMcdf;

namespace Majorsilence.Crystal.Parser.OleStorage;

/// <summary>
/// Reads named streams from an OLE Compound File Binary (.rpt container).
/// </summary>
public sealed class OleReader : IDisposable
{
    private readonly RootStorage _storage;
    private readonly long _fileSize;

    private OleReader(RootStorage storage, long fileSize) => (_storage, _fileSize) = (storage, fileSize);

    public static OleReader Open(string path) =>
        new(RootStorage.OpenRead(path), new FileInfo(path).Length);

    public static OleReader Open(Stream stream) =>
        new(RootStorage.Open(stream, StorageModeFlags.LeaveOpen), stream.Length);

    public bool HasStream(string name) =>
        _storage.ContainsEntry(name);

    public byte[] ReadStream(string name)
    {
        // Damaged file properties do not stop the report. SummaryInfoParser says which of them cannot be read.
        if (name == SummaryInfoParser.StreamName) return SummaryInfoParser.Read(_storage) ?? [];
        using var cfbStream = _storage.OpenStream(name);
        return ReadAll(cfbStream);
    }

    private byte[] ReadAll(CfbStream stream)
    {
        if (stream.Length < 0 || stream.Length > _fileSize) throw new InvalidDataException("A stream in the report claims to be longer than the file.");
        var buf = new byte[stream.Length];
        stream.ReadExactly(buf);
        return buf;
    }

    public IEnumerable<string> ListStreamNames() =>
        _storage.EnumerateEntries().Select(e => e.Name);

    /// <summary>Whether a stream exists at a '/'-separated path, as <see cref="ReadStreamAt"/> takes one.</summary>
    public bool HasStreamAt(string path)
    {
        string[] parts = path.Split('/');
        Storage storage = _storage;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            if (!storage.ContainsEntry(parts[i])) return false;
            storage = storage.OpenStorage(parts[i]);
        }
        return storage.ContainsEntry(parts[^1]);
    }

    /// <summary>
    /// Read a stream at a '/'-separated path (as produced by <see cref="EnumerateEntries"/>),
    /// walking through nested storages.
    /// </summary>
    public byte[] ReadStreamAt(string path)
    {
        string[] parts = path.Split('/');
        Storage storage = _storage;
        for (int i = 0; i < parts.Length - 1; i++)
            storage = storage.OpenStorage(parts[i]);
        using var cfbStream = storage.OpenStream(parts[^1]);
        return ReadAll(cfbStream);
    }

    /// <summary>
    /// Enumerate all entries in the compound document, optionally recursing into
    /// nested storages. Paths use '/' separators relative to the root storage.
    /// </summary>
    public IEnumerable<OleEntryInfo> EnumerateEntries(bool recursive = false) =>
        Enumerate(_storage, string.Empty, recursive);

    private static IEnumerable<OleEntryInfo> Enumerate(Storage storage, string prefix, bool recursive)
    {
        foreach (var entry in storage.EnumerateEntries())
        {
            string path = prefix.Length == 0 ? entry.Name : $"{prefix}/{entry.Name}";
            bool isStorage = entry.Type == EntryType.Storage;
            yield return new OleEntryInfo(path, isStorage, entry.Length);
            if (recursive && isStorage && storage.TryOpenStorage(entry.Name, out var child) && child is not null)
            {
                foreach (var nested in Enumerate(child, path, recursive))
                    yield return nested;
            }
        }
    }

    public void Dispose() => _storage.Dispose();
}

/// <summary>An entry (stream or storage) inside an OLE compound document.</summary>
public sealed record OleEntryInfo(string Path, bool IsStorage, long Length);
