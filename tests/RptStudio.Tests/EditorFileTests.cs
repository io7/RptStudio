using System.Diagnostics;
using Xunit;

namespace RptStudio.Tests;

public sealed class EditorFileTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("RptStudioTests-").FullName;
    private string PathFor(string file) => Path.Combine(folder, file);
    public void Dispose() => Directory.Delete(folder, recursive: true);

    [Fact]
    public async Task OnlyOneCreatorCanPublishANewReport()
    {
        for (int i = 0; i < 8; i++)
        {
            string path = PathFor($"Nytt råutkast {i}.rpt");
            using var start = new Barrier(2);
            Task<bool> Create(byte marker) => Task.Factory.StartNew(() =>
            {
                start.SignalAndWait();
                try { EditorFile.Write(path, [marker], null, createNew: true); return true; }
                catch (IOException) { return false; }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            bool[] results = await Task.WhenAll(Create(1), Create(2));
            Assert.Single(results, success => success);
            var original = new byte[] { (byte)(results[0] ? 1 : 2) };
            Assert.Equal(original, File.ReadAllBytes(path));
            Assert.Throws<IOException>(() => EditorFile.Write(path, [3], null, createNew: true));
            Assert.Equal(original, File.ReadAllBytes(path));
        }
        Assert.Equal(8, Directory.GetFiles(folder).Length);
    }

    [Fact]
    public void WritesNewCopiesAndReplacesAnExistingVersion()
    {
        var original = new byte[] { 1, 2, 3 };
        var updated = new byte[] { 1, 2, 4 };
        string path = PathFor("Layout.rpt");
        EditorFile.Write(path, original, null);
        EditorFile.Write(path, updated, original);
        Assert.Equal(updated, EditorFile.Read(path));
        EditorFile.Write(PathFor("Copy.rpt"), updated, null);
        Assert.Equal(updated, EditorFile.Read(PathFor("Copy.rpt")));
    }

    [Fact]
    public void RefusesToOverwriteAnExternallyEditedOrRemovedFile()
    {
        var original = new byte[] { 1, 2, 3 };
        var external = new byte[] { 3, 2, 1 };
        string path = PathFor("Layout.rpt");
        File.WriteAllBytes(path, external);
        Assert.Throws<IOException>(() => EditorFile.Write(path, new byte[] { 5 }, original));
        Assert.Equal(external, File.ReadAllBytes(path));
        File.Delete(path);
        Assert.Throws<IOException>(() => EditorFile.Write(path, original, original));
        Assert.Empty(Directory.EnumerateFiles(folder));
    }

    [Fact]
    public async Task OnlyOneOfTwoConcurrentEditsBasedOnTheSameFileCanWin()
    {
        var original = new byte[] { 1, 2, 3 };
        string path = PathFor("Layout.rpt");
        // Windows named the replaced file in one of some hundred runs. The other editor then got "Access to the path is denied".
        for (int round = 0; round < 300; round++)
        {
            File.WriteAllBytes(path, original);
            using var start = new Barrier(2);
            Task<Exception?> Save(byte marker) => Task.Factory.StartNew(() =>
            {
                start.SignalAndWait();
                return Record.Exception(() => EditorFile.Write(path, [marker], original));
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            var results = await Task.WhenAll(Save(0), Save(1));
            var loser = Assert.IsType<IOException>(Assert.Single(results, e => e != null));
            Assert.StartsWith("The report changed on disk.", loser.Message);
            Assert.Equal([(byte)(results[0] == null ? 0 : 1)], File.ReadAllBytes(path));
            Assert.Single(Directory.EnumerateFiles(folder));
        }
    }

    [Theory]
    [InlineData("the file as it was asked for", 1, Asked)]
    [InlineData("a link", 2, @"D:\Shared\Layout.rpt", @"D:\Shared\Layout.rpt")]
    [InlineData("a link that is changed", 3, @"D:\Shared\Layout.rpt", @"E:\New\Layout.rpt", @"E:\New\Layout.rpt")]
    [InlineData("a file that is replaced", 3, @"C:\$Extend\$Deleted\0015000000017A3A6F1B8C2D", Asked, Asked)]
    [InlineData("a file whose backup is still there", 3, @"C:\Reports\.rptstudio-1.bak", Asked, Asked)]
    [InlineData("a file that is replaced twice", 4, @"C:\$Extend\$Deleted\0015", @"C:\$Extend\$Deleted\0016", Asked, Asked)]
    [InlineData("a link to a file that is replaced", 4, @"D:\Shared\Layout.rpt", @"D:\$Extend\$Deleted\0015", @"D:\Shared\Layout.rpt", @"D:\Shared\Layout.rpt")]
    [InlineData("a file on a share that is replaced", 3, @"\\server\$Extend\$Deleted\0015", @"\\server\reports\Layout.rpt", @"\\server\reports\Layout.rpt")]
    public void ThePathOfAReplacedFileIsNotUsed(string file, int asked, params string[] answers)
    {
        int count = 0;
        Assert.True(answers[^1] == EditorFile.Settle(Asked, () => answers[count++]), file);
        Assert.Equal(asked, count);
    }

    private const string Asked = @"C:\Reports\Layout.rpt";

    [Fact]
    public void AFileThatIsReplacedAllTheTimeIsNotSaved()
    {
        int count = 0;
        Assert.Equal("Another editor is saving this file.",
            Assert.Throws<IOException>(() => EditorFile.Settle(Asked, () => @"C:\$Extend\$Deleted\" + count++)).Message);
        Assert.Equal(10, count);
    }

    // What Windows answers for a file that was opened before another editor saved it, on a local disk and on a share.
    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void WindowsNamesTheOldFileAndTheNextAnswerIsRight(bool share)
    {
        string path = PathFor("Layout.rpt");
        File.WriteAllBytes(path, [1]);
        path = EditorFile.ResolvePath(path);
        if (share)
        {
            path = @"\\localhost\" + path[0] + "$" + path[2..];
            if (!File.Exists(path)) return; // Only an administrator has this share.
        }
        Assert.Equal(path, EditorFile.ResolvePath(path), ignoreCase: true);
        using var opened = EditorFile.OpenForResolution(path);
        EditorFile.Write(path, [2], [1]);
        string old = EditorFile.FinalPath(opened, path);
        if (!share) Assert.Contains(@"\$Extend\$Deleted\", old);
        bool first = true;
        string settled = EditorFile.Settle(path, () => { string answer = first ? old : EditorFile.ResolvePath(path); first = false; return answer; });
        Assert.Equal(path, settled, ignoreCase: true);
        File.Delete(path);
        Assert.Equal(path, EditorFile.ResolvePath(path), ignoreCase: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ATransientWindowsReplacementDenialRechecksTheCurrentRevision(bool externalSave)
    {
        byte[] original = [1, 2, 3], edited = [4, 5], external = [6];
        string path = PathFor("Layout.rpt"), staged = PathFor("staged.tmp");
        File.WriteAllBytes(path, original);
        File.WriteAllBytes(staged, edited);
        int attempts = 0;
        void Replace(string from, string to)
        {
            if (++attempts == 1)
            {
                if (externalSave)
                {
                    string other = PathFor("other.tmp");
                    File.WriteAllBytes(other, external);
                    EditorFile.ReplaceWithBackup(other, to, File.Replace);
                }
                throw new UnauthorizedAccessException("Temporary replacement denial.");
            }
            EditorFile.ReplaceWithBackup(from, to, File.Replace);
        }
        void Save() => EditorFile.ReplaceCurrent(staged, path, System.Security.Cryptography.SHA256.HashData(original), Replace);
        if (externalSave)
        {
            Assert.Contains("changed on disk", Assert.Throws<IOException>(Save).Message);
            Assert.Equal(1, attempts);
            Assert.Equal(external, File.ReadAllBytes(path));
            Assert.Equal(edited, File.ReadAllBytes(staged));
        }
        else
        {
            Save();
            Assert.Equal(2, attempts);
            Assert.Equal(edited, File.ReadAllBytes(path));
        }
    }

    [Theory]
    [InlineData("missing stage", 1, "staged=Missing, destination=Present, backup=Missing")]
    [InlineData("missing destination", 1, "staged=Present, destination=Missing, backup=Missing")]
    [InlineData("backup exists", 1, "staged=Present, destination=Present, backup=Present")]
    [InlineData("persistent denial", 4, "staged=Present, destination=Present, backup=Missing")]
    public void ReplacementDenialReportsFileStatesWhenRetryIsUnsafeOrExhausted(
        string condition, int expectedAttempts, string states)
    {
        string path = PathFor("Layout.rpt"), staged = PathFor("edited.tmp");
        File.WriteAllText(path, "original");
        File.WriteAllText(staged, "new edit");
        var denial = new UnauthorizedAccessException();
        int attempts = 0;
        var error = Assert.Throws<IOException>(() => EditorFile.ReplaceCurrent(staged, path, null, (from, to) =>
        {
            attempts++;
            if (condition == "missing stage") File.Move(from, PathFor("moved.tmp"));
            if (condition == "missing destination") File.Move(to, PathFor("moved.rpt"));
            if (condition == "backup exists") File.WriteAllText(Path.ChangeExtension(from, ".bak"), "recovery");
            throw denial;
        }));

        Assert.Equal(expectedAttempts, attempts);
        Assert.Same(denial, error.InnerException);
        Assert.Contains("Win32 5", error.Message);
        Assert.Contains(states, error.Message);
        Assert.Equal("original", File.ReadAllText(condition == "missing destination" ? PathFor("moved.rpt") : path));
    }

    [Theory]
    [InlineData("Layout.rpt")]
    [InlineData("edited.tmp")]
    public void UnreadableFileAttributesDoNotRuleOutARetry(string temporarilyUnreadable)
    {
        string path = PathFor("Layout.rpt"), staged = PathFor("edited.tmp");
        File.WriteAllText(path, "original");
        File.WriteAllText(staged, "new edit");
        int attempts = 0, denied = 0;
        FileAttributes Probe(string file)
        {
            if (file != PathFor(temporarilyUnreadable)) return File.GetAttributes(file);
            denied++;
            throw new UnauthorizedAccessException();
        }
        EditorFile.ReplaceCurrent(staged, path, null, (from, to) =>
        {
            if (++attempts == 1) throw new UnauthorizedAccessException();
            EditorFile.ReplaceWithBackup(from, to, File.Replace);
        }, getAttributes: Probe);
        Assert.Equal(1, denied);
        Assert.Equal(2, attempts);
        Assert.Equal("new edit", File.ReadAllText(path));
    }

    [Fact]
    public void AnUnqueryableBackupBlocksRetry()
    {
        string path = PathFor("Layout.rpt"), staged = PathFor("edited.tmp"), backup = PathFor("edited.bak");
        File.WriteAllText(path, "original");
        File.WriteAllText(staged, "new edit");
        File.WriteAllText(backup, "recovery");
        int attempts = 0;
        var error = Assert.Throws<IOException>(() => EditorFile.ReplaceCurrent(staged, path, null, (_, _) =>
        {
            attempts++;
            throw new UnauthorizedAccessException();
        }, getAttributes: file => file == backup ? throw new UnauthorizedAccessException() : File.GetAttributes(file)));
        Assert.Equal(1, attempts);
        Assert.Contains("backup=Unknown", error.Message);
        Assert.Equal("recovery", File.ReadAllText(backup));
    }

    private sealed class WindowsFactAttribute : FactAttribute
    {
        public WindowsFactAttribute()
        {
            if (!OperatingSystem.IsWindows()) Skip = "Requires Windows file sharing and replacement semantics.";
        }
    }

    private sealed class WindowsTheoryAttribute : TheoryAttribute
    {
        public WindowsTheoryAttribute()
        {
            if (!OperatingSystem.IsWindows()) Skip = "Requires Windows file sharing and replacement semantics.";
        }
    }

    [WindowsFact]
    public void APathResolutionHandleAllowsWindowsReplacement()
    {
        string path = PathFor("Layout.rpt"), staged = PathFor("edited.tmp");
        File.WriteAllText(path, "original");
        File.WriteAllText(staged, "new edit");
        using var handle = EditorFile.OpenForResolution(path);
        Assert.False(handle.IsInvalid);
        EditorFile.ReplaceWithBackup(staged, path, File.Replace);
        Assert.Equal("new edit", File.ReadAllText(path));
    }

    [WindowsFact]
    public void AReadHandleBlockingDeletionOfTheStageReportsAnIoFailure()
    {
        string path = PathFor("Layout.rpt"), staged = PathFor("edited.tmp");
        File.WriteAllText(path, "original");
        File.WriteAllText(staged, "new edit");
        using var reader = File.Open(staged, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var error = Assert.Throws<IOException>(() => EditorFile.ReplaceCurrent(staged, path, null,
            (from, to) => EditorFile.ReplaceWithBackup(from, to, File.Replace)));
        int code = (error.InnerException ?? error).HResult & 0xffff;
        Assert.Contains(code, new[] { 5, 32, 1176 });
        Assert.Equal("original", File.ReadAllText(path));
        Assert.Equal("new edit", File.ReadAllText(staged));
    }

    [WindowsFact]
    public void ADeletePendingDestinationReportsAnIoFailureAndPreservesTheStage()
    {
        string path = PathFor("Layout.rpt"), staged = PathFor("edited.tmp");
        File.WriteAllText(path, "original");
        File.WriteAllText(staged, "new edit");
        using var reader = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        File.Delete(path);
        Assert.ThrowsAny<IOException>(() => EditorFile.ReplaceCurrent(staged, path, null,
            (from, to) => EditorFile.ReplaceWithBackup(from, to, File.Replace)));
        Assert.Equal("new edit", File.ReadAllText(staged));
    }

    [Fact]
    public void LateReplacementFailureRestoresThePreviousFileAndKeepsTheEditAvailable()
    {
        string target = PathFor("Invoice.rpt"), staged = PathFor("edited.tmp");
        File.WriteAllText(target, "original");
        File.WriteAllText(staged, "new edit");
        Assert.Throws<IOException>(() => EditorFile.ReplaceWithBackup(staged, target, (_, path, backup) =>
        {
            File.Move(path, backup);
            throw new IOException("Simulated late replacement failure.", unchecked((int)0x80070499));
        }));
        Assert.Equal("original", File.ReadAllText(target));
        Assert.Equal("new edit", File.ReadAllText(staged));
        Assert.False(File.Exists(Path.ChangeExtension(staged, ".bak")));
    }

    [Fact]
    public void FailedRollbackKeepsBothTheExternalFileAndTheOriginalForRecovery()
    {
        string target = PathFor("Invoice.rpt"), staged = PathFor("edited.tmp");
        File.WriteAllText(target, "original");
        File.WriteAllText(staged, "new edit");
        var error = Assert.Throws<IOException>(() => EditorFile.ReplaceWithBackup(staged, target, (_, path, backup) =>
        {
            File.Move(path, backup);
            File.WriteAllText(path, "external save");
            throw new IOException("Simulated late replacement failure.", unchecked((int)0x80070499));
        }));
        string recovery = Path.ChangeExtension(staged, ".bak");
        Assert.Contains(recovery, error.Message);
        Assert.Equal("original", File.ReadAllText(recovery));
        Assert.Equal("external save", File.ReadAllText(target));
        Assert.Equal("new edit", File.ReadAllText(staged));
    }

    [Fact]
    public void WindowsDirectoryJunctionUsesTheSameRevisionAndSaveLock()
    {
        if (!OperatingSystem.IsWindows()) return;
        string physical = Directory.CreateDirectory(PathFor("physical")).FullName;
        string alias = PathFor("alias");
        using var command = Process.Start(new ProcessStartInfo("cmd.exe")
        {
            Arguments = $"/d /c mklink /J \"{alias}\" \"{physical}\"",
            UseShellExecute = false
        })!;
        command.WaitForExit();
        Assert.Equal(0, command.ExitCode);
        try
        {
            string path = Path.Combine(physical, "sample.rpt"), linked = Path.Combine(alias, "sample.rpt");
            Assert.Equal(EditorFile.ResolvePath(path), EditorFile.ResolvePath(linked));
            byte[] original = [1, 2, 3];
            File.WriteAllBytes(path, original);
            Assert.Equal(EditorFile.ResolvePath(path), EditorFile.ResolvePath(linked));
            string[] targets = [path, linked];
            int accepted = 0;
            Parallel.For(0, targets.Length, i =>
            {
                try { EditorFile.Write(targets[i], [(byte)i], original); Interlocked.Increment(ref accepted); }
                catch (IOException) { }
            });
            Assert.Equal(1, accepted);
            Assert.Single(File.ReadAllBytes(path));
            File.Delete(path);
            Assert.Throws<IOException>(() => EditorFile.Write(linked, original, original));
            Assert.Empty(Directory.EnumerateFiles(physical));
        }
        finally { Directory.Delete(alias); }
    }
}
