using RptStudio.VisualStudio;
using Xunit;

namespace RptStudio.Tests;

public sealed class EditorFileTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("RptStudioTests-").FullName;
    private string PathFor(string file) => Path.Combine(folder, file);
    public void Dispose() => Directory.Delete(folder, recursive: true);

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
}
