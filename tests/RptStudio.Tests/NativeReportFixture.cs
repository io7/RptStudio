using Majorsilence.Crystal.Parser.Chunks;
using OpenMcdf;
using RptStudio.Core;

namespace RptStudio.Tests;

internal static class NativeReportFixture
{
    internal static SavedReportClock Clock(byte[] file, string storage = "")
    {
        var payload = ContentsCodec.Decode(StreamBytes(file, storage));
        return NativeSubreportDirectory.Read(TslvReader.ReadAll(payload)[0])!.Modification;
    }

    internal static byte[] Payload(byte[] file) => ContentsCodec.Decode(StreamBytes(file));
    internal static byte[] StreamBytes(byte[] bytes, string scope = "", string name = "Contents")
    {
        using var root = RootStorage.Open(new MemoryStream(bytes));
        using var stream = (scope.Length == 0 ? (Storage)root : root.OpenStorage(scope)).OpenStream(name);
        byte[] contents = new byte[stream.Length];
        stream.ReadExactly(contents);
        return contents;
    }

    internal static byte[] ReplaceContents(byte[] bytes, string scope, Func<byte[], byte[]> replace)
    {
        using var file = new MemoryStream();
        file.Write(bytes); file.Position = 0;
        using (var root = RootStorage.Open(file, StorageModeFlags.LeaveOpen))
        using (var stream = (scope.Length == 0 ? (Storage)root : root.OpenStorage(scope)).OpenStream("Contents"))
        {
            byte[] contents = new byte[stream.Length];
            stream.ReadExactly(contents);
            byte[] next = replace(contents);
            stream.SetLength(next.Length); stream.Position = 0; stream.Write(next);
        }
        return file.ToArray();
    }

    /// <summary>Puts a text of the same length in place of each one in the design, as another program can have stored it.</summary>
    internal static byte[] ReplaceText(byte[] bytes, string old, string next) => ReplaceContents(bytes, "", encoded =>
    {
        byte[] payload = ContentsCodec.Decode(encoded), from = System.Text.Encoding.UTF8.GetBytes(old), to = System.Text.Encoding.UTF8.GetBytes(next);
        if (from.Length != to.Length) throw new ArgumentException("Use a text of the same length.");
        int found = 0;
        // The records mask their data with a number of their own.
        for (int mask = 0; mask < 256; mask++)
        {
            byte[] masked = [.. from.Select(b => (byte)(b ^ mask))];
            for (int at; (at = payload.AsSpan().IndexOf(masked)) >= 0; found++)
                for (int i = 0; i < to.Length; i++) payload[at + i] = (byte)(to[i] ^ mask);
        }
        return found > 0 ? ContentsCodec.Encode(payload, encoded) : throw new ArgumentException("The design has no such text.");
    });
}
