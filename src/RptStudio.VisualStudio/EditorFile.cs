using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace RptStudio.VisualStudio;

internal static class EditorFile
{
    private const int MaxFileSize = 16 * 1024 * 1024;

    public static byte[] Read(string name)
    {
        using var stream = new FileStream(name, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return Read(stream);
    }

    private static byte[] Read(FileStream stream)
    {
        if (stream.Length > MaxFileSize) throw new InvalidDataException("Choose a report of 16 MiB or less.");
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        return reader.ReadBytes((int)stream.Length);
    }

    // Stage the complete report beside its destination. Hold the previous version open
    // without write sharing during the comparison and replacement. The path mutex also
    // serializes two IDEs saving this same document.
    public static void Write(string destination, byte[] content, byte[]? expected)
    {
        destination = Path.GetFullPath(destination);
        using var sha = SHA256.Create();
        var key = sha.ComputeHash(Encoding.UTF8.GetBytes(destination.ToUpperInvariant()));
        using var mutex = new Mutex(false, "RptStudio.Save." + BitConverter.ToString(key).Replace("-", ""));
        try
        {
            try { if (!mutex.WaitOne(TimeSpan.FromSeconds(5))) throw new IOException("Another editor is saving this file."); }
            catch (AbandonedMutexException) { /* This thread now owns the mutex. */ }
            try { Replace(destination, content, expected); }
            finally { mutex.ReleaseMutex(); }
        }
        catch (FileNotFoundException) when (expected != null) { throw Changed(); }
    }

    private static void Replace(string destination, byte[] content, byte[]? expected)
    {
        string temporary = Path.Combine(Path.GetDirectoryName(destination)!, ".rptstudio-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stage = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stage.Write(content, 0, content.Length);
                stage.Flush(flushToDisk: true);
            }
            if (expected == null && !File.Exists(destination))
            {
                File.Move(temporary, destination);
                return;
            }
            using var guard = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (expected != null && (guard.Length != expected.Length || !Read(guard).SequenceEqual(expected)))
                throw Changed();
            File.Replace(temporary, destination, null);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static IOException Changed() =>
        new("The report changed on disk. Use Save As to keep your edits in a separate file, or reopen the report.");
}
