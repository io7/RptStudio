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
}
