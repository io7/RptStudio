using System.Text;
using OpenMcdf;

namespace RptStudio.Core.Legacy85;

internal static class LegacyLayoutReader
{
    internal static LegacyLayout Inspect(Storage storage, byte[] contents, Encoding encoding)
    {
        LegacyModel model;
        try { model = LegacyGrammar.Read(contents, encoding); }
        catch (InvalidDataException)
        {
            // Keep the existing class and field inspection available on partial
            // archives and other variants. Never report partial layout counts.
            return new(0, 0, 0, "This archive uses a layout that RptStudio cannot count.");
        }
        string? problem = null;
        if (!EmptySectionStreams(storage))
            problem = "This report contains additional section data that RptStudio cannot read.";
        return new(model.Areas.Count, model.Sections.Count, model.Objects.Count, problem);
    }

    internal static LegacyDatabase? Database(Storage storage, Encoding encoding)
    {
        if (!storage.TryOpenStream("Database (TLV)", out var stream)) return null;
        using (stream)
        {
            if (stream.Length > ReportDocument.MaxFileSize) throw MfcArchive.Invalid();
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            return LegacyDatabaseReader.Read(bytes, encoding);
        }
    }

    internal static bool EmptySectionStreams(Storage storage)
    {
        Span<byte> buffer = stackalloc byte[1024];
        long budget = ReportDocument.MaxFileSize;
        foreach (var entry in storage.EnumerateEntries())
        {
            if (!entry.Name.StartsWith("Contents SS ", StringComparison.OrdinalIgnoreCase)) continue;
            if (!storage.TryOpenStream(entry.Name, out var stream)) return false;
            using (stream)
            {
                if (stream.Length > budget) return false;
                budget -= stream.Length;
                for (long remaining = stream.Length; remaining > 0;)
                {
                    var part = buffer[..(int)Math.Min(buffer.Length, remaining)];
                    stream.ReadExactly(part);
                    if (part.IndexOfAnyExcept((byte)0) >= 0) return false;
                    remaining -= part.Length;
                }
            }
        }
        return true;
    }
}
