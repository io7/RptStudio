using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace RptStudio;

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

    public static void Write(string destination, byte[] content, byte[]? expected)
    {
        destination = Path.GetFullPath(destination);
        var stagingId = Guid.NewGuid();
        string temporary = StagingPath(destination, stagingId);
        try
        {
            using (var stage = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stage.Write(content, 0, content.Length);
                stage.Flush(flushToDisk: true);
            }
            using var sha = SHA256.Create();
            Commit(destination, stagingId, expected == null ? null : sha.ComputeHash(expected));
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static string StagingPath(string destination, Guid id) =>
        Path.Combine(Path.GetDirectoryName(destination)!, ".rptstudio-" + id.ToString("D") + ".tmp");

    // Both IDEs use the same path mutex. Keep the revision check and replacement
    // together even when the staged reports were prepared by different processes.
    public static void Commit(string destination, Guid stagingId, byte[]? expectedHash)
    {
        destination = Path.GetFullPath(destination);
        if (expectedHash != null && expectedHash.Length != 32) throw new ArgumentException("Invalid report revision.");
        string staged = StagingPath(destination, stagingId);
        using var sha = SHA256.Create();
        var key = sha.ComputeHash(Encoding.UTF8.GetBytes(destination.ToUpperInvariant()));
        using var mutex = new Mutex(false, "RptStudio.Save." + BitConverter.ToString(key).Replace("-", ""));
        try { if (!mutex.WaitOne(TimeSpan.FromSeconds(5))) throw new IOException("Another editor is saving this file."); }
        catch (AbandonedMutexException) { /* This thread now owns the mutex. */ }
        try
        {
            if (expectedHash == null && !File.Exists(destination))
            {
                File.Move(staged, destination);
                return;
            }
            using var guard = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (expectedHash != null && (guard.Length > MaxFileSize || !sha.ComputeHash(guard).SequenceEqual(expectedHash)))
                throw Changed();
            File.Replace(staged, destination, null);
        }
        catch (FileNotFoundException) when (expectedHash != null) { throw Changed(); }
        finally { mutex.ReleaseMutex(); }
    }

    private static IOException Changed() =>
        new("The report changed on disk. Use Save As to keep your edits in a separate file, or reopen the report.");
}
