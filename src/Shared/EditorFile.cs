using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace RptStudio;

internal static class EditorFile
{
    private const int MaxFileSize = 16 * 1024 * 1024;

    // The WPF host targets .NET Framework. Ask Windows for the same final path that
    // VS Code obtains with realpath, including directory junctions and file symlinks.
    public static string ResolvePath(string path)
    {
        string full = Path.GetFullPath(path);
        return Environment.OSVersion.Platform == PlatformID.Win32NT ? Settle(full, () => FinalPath(full)) : full;
    }

    // Another editor can replace the file after it is opened here and before Windows is asked for its path. The answer is
    // then the new place of the old file: its backup, or \$Extend\$Deleted\ when that is deleted. The next answer is for the
    // file that is there now, so a path counts when it is the one asked for, or when two answers in a row agree.
    internal static string Settle(string path, Func<string> ask)
    {
        for (int attempt = 0; attempt < 10; attempt++)
        {
            string answer = ask();
            if (answer == path) return answer;
            path = answer;
        }
        throw new IOException("Another editor is saving this file.");
    }

    private static string FinalPath(string full)
    {
        using var handle = OpenForResolution(full);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            if (error != 2 && error != 3) return full;
            string? parent = Path.GetDirectoryName(full);
            return parent == null ? full : Path.Combine(ResolvePath(parent), Path.GetFileName(full));
        }
        return FinalPath(handle, full);
    }

    internal static string FinalPath(SafeFileHandle handle, string full)
    {
        var name = new StringBuilder(512);
        uint flags = 0;
        while (true)
        {
            uint length = GetFinalPathNameByHandle(handle, name, (uint)name.Capacity, flags);
            if (length == 0)
            {
                int error = Marshal.GetLastWin32Error();
                // SMB may allow access to the file but deny normalization of its parent directories.
                if (error == 5 && flags == 0) { flags = 8; continue; } // FILE_NAME_OPENED
                // A share or virtual disk can allow reads without supporting final-path lookup.
                return full;
            }
            if (length < name.Capacity) break;
            name.EnsureCapacity(checked((int)length + 1));
        }
        string result = name.ToString();
        if (result.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + result.Substring(8);
        return result.StartsWith(@"\\?\", StringComparison.Ordinal) && result.Length > 5 && result[5] == ':'
            ? result.Substring(4) : result;
    }

    internal static SafeFileHandle OpenForResolution(string full)
    {
        const uint directoryAccess = 0x02000000; // FILE_FLAG_BACKUP_SEMANTICS permits opening directories.
        return CreateFile(full, 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero,
            FileMode.Open, directoryAccess, IntPtr.Zero);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share,
        IntPtr security, FileMode mode, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint length, uint flags);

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

    public static void Write(string destination, byte[] content, byte[]? expected, bool createNew = false)
    {
        destination = createNew ? Path.GetFullPath(destination) : ResolvePath(destination);
        var stagingId = Guid.NewGuid();
        string temporary = StagingPath(destination, stagingId);
        bool published = false;
        try
        {
            using (var stage = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stage.Write(content, 0, content.Length);
                stage.Flush(flushToDisk: true);
            }
            if (createNew)
            {
                try { PublishNew(temporary, destination); }
                catch (IOException ex) when (File.Exists(destination))
                { throw new IOException("A file already has that name. Choose an unused report filename.", ex); }
                published = true;
                return;
            }
            using var sha = SHA256.Create();
            Commit(destination, stagingId, expected == null ? null : sha.ComputeHash(expected));
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception cleanup) when (published && (cleanup is IOException or UnauthorizedAccessException))
            { System.Diagnostics.Debug.WriteLine(cleanup.Message); }
        }
    }

    private static void PublishNew(string staged, string destination)
    {
#if NET
        if (!OperatingSystem.IsWindows())
        {
            // File.Move on Unix can check an absent name and then rename over a competing writer.
            // The staged file is in this directory. Both exclusive rename and link publish it whole.
            try
            {
                const int currentDirectory = -100; // Linux AT_FDCWD
                const uint renameNoReplace = 1, renameExclusive = 4; // Linux RENAME_NOREPLACE, Darwin RENAME_EXCL
                if (OperatingSystem.IsLinux() && LinuxRename(currentDirectory, staged, currentDirectory, destination, renameNoReplace) == 0) return;
                if (OperatingSystem.IsMacOS() && MacRename(staged, destination, renameExclusive) == 0) return;
            }
            catch (EntryPointNotFoundException) { /* Older systems can still publish with link. */ }
            if (UnixLink(staged, destination) == 0) return;
            var error = new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
            throw new IOException($"Could not create '{destination}'. {error.Message}", error);
        }
#endif
        File.Move(staged, destination);
    }

#if NET
    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static extern int LinuxRename(int fromDirectory, string from, int toDirectory, string to, uint flags);
    [DllImport("libc", EntryPoint = "renamex_np", SetLastError = true)]
    private static extern int MacRename(string from, string to, uint flags);
    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int UnixLink(string existing, string link);
#endif

    private static string StagingPath(string destination, Guid id) =>
        Path.Combine(Path.GetDirectoryName(destination)!, ".rptstudio-" + id.ToString("D") + ".tmp");

    // Both IDEs use the same path mutex. Keep the revision check and replacement
    // together even when the staged reports were prepared by different processes.
    public static void Commit(string destination, Guid stagingId, byte[]? expectedHash)
    {
        if (expectedHash != null && expectedHash.Length != 32) throw new ArgumentException("Invalid report revision.");
        destination = ResolvePath(destination);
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
            if (Environment.OSVersion.Platform == PlatformID.Win32NT)
                ReplaceCurrent(staged, destination, expectedHash, (source, target) => ReplaceWithBackup(source, target, File.Replace));
            else
                ReplaceCurrent(staged, destination, expectedHash, (source, target) => File.Replace(source, target, null), retrySharing: false);
        }
        catch (FileNotFoundException) when (expectedHash != null) { throw Changed(); }
        finally { mutex.ReleaseMutex(); }
    }

    internal static void ReplaceCurrent(string staged, string destination, byte[]? expectedHash,
        Action<string, string> replace, bool retrySharing = true, Func<string, FileAttributes>? getAttributes = null)
    {
        using var sha = SHA256.Create();
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var guard = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (expectedHash != null && (guard.Length > MaxFileSize || !sha.ComputeHash(guard).SequenceEqual(expectedHash)))
                    throw Changed();
                replace(staged, destination);
                return;
            }
            // Windows can briefly deny replacement while another handle is closing.
            // Reopen and check the destination revision on every attempt under the same mutex.
            catch (Exception error) when (retrySharing && (error is IOException or UnauthorizedAccessException)
                && (error.HResult & 0xffff) is 5 or 32 or 33)
            {
                getAttributes ??= File.GetAttributes;
                var source = State(staged, getAttributes);
                var target = State(destination, getAttributes);
                var backup = State(Path.ChangeExtension(staged, ".bak"), getAttributes);
                // File.Exists also returns false on access denial. Only retry when we
                // know there is no backup and neither input is known to be missing.
                if (attempt >= 3 || source == FileState.Missing || target == FileState.Missing || backup != FileState.Missing)
                    throw new IOException($"Could not save the report (Win32 {error.HResult & 0xffff}, " +
                        $"staged={source}, destination={target}, backup={backup}).", error);
                Thread.Sleep(25 << attempt);
            }
        }
    }

    private enum FileState { Missing, Present, Unknown }

    private static FileState State(string path, Func<string, FileAttributes> getAttributes)
    {
        try { getAttributes(path); return FileState.Present; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        { return FileState.Missing; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return FileState.Unknown; }
    }

    // ReplaceFileW can move the old file before reporting an error. A named backup
    // keeps that revision reachable even if another writer takes the destination.
    internal static void ReplaceWithBackup(string staged, string destination, Action<string, string, string> replace)
    {
        string backup = Path.ChangeExtension(staged, ".bak");
        try { replace(staged, destination, backup); }
        catch (Exception failure) when ((failure is IOException or UnauthorizedAccessException) &&
            ((failure.HResult & 0xffff) == 1177 || File.Exists(backup)))
        {
            try { File.Move(backup, destination); }
            catch (Exception restore) when (restore is IOException or UnauthorizedAccessException)
            {
                throw new IOException($"Could not restore the original report. Its recovery path is '{backup}'.",
                    new AggregateException(failure, restore));
            }
            throw;
        }
        // The new revision is already committed. A cleanup failure must not mark the save as failed.
        try { File.Delete(backup); }
        catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
        { System.Diagnostics.Debug.WriteLine(cleanup.Message); }
    }

    private static IOException Changed() =>
        new("The report changed on disk. Use Save As to keep your edits in a separate file, or reopen the report.");
}
