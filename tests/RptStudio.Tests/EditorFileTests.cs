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
    public void OnlyOneOfTwoConcurrentEditsBasedOnTheSameFileCanWin()
    {
        var original = new byte[] { 1, 2, 3 };
        string path = PathFor("Layout.rpt");
        File.WriteAllBytes(path, original);
        int accepted = 0;
        Parallel.For(0, 2, i =>
        {
            try { EditorFile.Write(path, new[] { (byte)(i + 10) }, original); Interlocked.Increment(ref accepted); }
            catch (IOException) { }
        });
        Assert.Equal(1, accepted);
        Assert.Single(File.ReadAllBytes(path));
        Assert.Single(Directory.EnumerateFiles(folder));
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
