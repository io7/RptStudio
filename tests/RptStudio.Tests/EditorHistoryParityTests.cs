using System.Text.Json;
using RptStudio.EditorHost;
using Xunit;
using Host = RptStudio.VisualStudio;

namespace RptStudio.Tests;

// Shared gesture-count parity test for Visual Studio's EditorHistory against
// tests/fixtures/editor-history-scenarios.json (run alongside VS Code's
// src/RptStudio.VSCode/test/editor-history-parity.test.cjs).
public sealed class EditorHistoryParityTests
{
    private sealed record BoundsSpec(int Left, int Top, int Width, int Height);
    private sealed record PropertySpec(string Key, string Value);
    private sealed record GestureSpec(
        string Id, string Action, int? Section, string? Kind, string? Name, string? Target,
        BoundsSpec? Bounds, int? WidthTwips, string[]? Inputs, bool Cancel, PropertySpec[]? Properties, int ExpectedSteps);
    private sealed record DivergenceSpec(string Id, string Vscode, string VisualStudio, string? VisualStudioFile, int? VisualStudioClearCalls, string? WebFile, string Marker);
    private sealed record ScenarioFile(string Fixture, GestureSpec[] Gestures, int ExpectedTotalSteps, DivergenceSpec[] Divergences);

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private static ScenarioFile LoadScenarios() =>
        JsonSerializer.Deserialize<ScenarioFile>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "editor-history-scenarios.json")), Json)
        ?? throw new InvalidDataException("Missing editor-history-scenarios.json.");

    private static async Task<byte[]> RunWorkerAsync(string command, byte[] file, byte[]? request = null)
    {
        using var input = new MemoryStream();
        await Host.EngineTransport.WriteInputAsync(input, file, request, null);
        input.Position = 0;
        using var output = new MemoryStream();
        using var error = new StringWriter();
        int exit = await EditorWorker.Run([command], input, output, error);
        Assert.True(exit == 0, $"{command} exited with {exit}: {error}");
        return output.ToArray();
    }

    private static async Task<Host.TemplateLayout> InspectAsync(byte[] bytes) =>
        Host.EngineJson.Deserialize<Host.TemplateLayout>(await RunWorkerAsync("inspect", bytes));

    private static async Task<byte[]> WriteAsync(byte[] bytes, Host.TemplateWrite write) =>
        await RunWorkerAsync("edit-v1", bytes, Host.EngineJson.Serialize(write));

    private static Host.TemplateObject FindObject(Host.TemplateLayout layout, string name) =>
        layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name);

    private static Host.TemplateObject? TryFindObject(Host.TemplateLayout layout, string name) =>
        layout.Sections.SelectMany(s => s.Objects).SingleOrDefault(o => o.Name == name);

    private static Host.TemplateBounds EffectiveBounds(Host.TemplateChanges edits, Host.TemplateObject obj) =>
        edits.Bounds.TryGetValue(obj.Id, out var pending) ? pending : obj.Bounds;

    private static string EffectiveCaption(Host.TemplateChanges edits, Host.TemplateObject obj) =>
        edits.Labels.TryGetValue(obj.Id, out var pending) ? pending : obj.Text;

    [Fact]
    public async Task VisualStudioHistoryCountsOneStepPerSharedGestureAndRoundTripsUndoRedo()
    {
        var scenarios = LoadScenarios();
        byte[] bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, Path.GetFileName(scenarios.Fixture)));
        var layout = await InspectAsync(bytes);
        var edits = new Host.TemplateChanges { Revision = layout.Revision, WriteVersion = layout.WriteVersion };
        var history = new Host.EditorHistory();
        int recordedSteps = 0;

        void Record(Func<bool> undo, Func<bool> redo)
        {
            history.Record(undo, redo);
            recordedSteps++;
        }

        // Apply each shared gesture using Visual Studio's own pending-vs-structural history rules.
        foreach (var gesture in scenarios.Gestures)
        {
            int beforeSteps = recordedSteps;
            switch (gesture.Action)
            {
                case "insertControl":
                {
                    var beforeBytes = bytes;
                    var beforeLayout = layout;
                    var beforeEdits = edits.Copy();
                    var b = gesture.Bounds!;
                    var nextBytes = await WriteAsync(bytes, new Host.TemplateWrite
                    {
                        Revision = layout.Revision!,
                        Changes = edits,
                        Insert = new Host.TemplateInsertion
                        {
                            Scope = "",
                            Section = gesture.Section!.Value,
                            Kind = gesture.Kind!,
                            Name = gesture.Name!,
                            Bounds = new Host.TemplateBounds { Left = b.Left, Top = b.Top, Width = b.Width, Height = b.Height }
                        }
                    });
                    var nextLayout = await InspectAsync(nextBytes);
                    bytes = nextBytes;
                    layout = nextLayout;
                    edits = new Host.TemplateChanges { Revision = layout.Revision, WriteVersion = layout.WriteVersion };
                    Record(
                        () => { bytes = beforeBytes; layout = beforeLayout; edits = beforeEdits.Copy(); return true; },
                        () => { bytes = nextBytes; layout = nextLayout; edits = new Host.TemplateChanges { Revision = nextLayout.Revision, WriteVersion = nextLayout.WriteVersion }; return true; });
                    break;
                }
                case "setBounds":
                {
                    var obj = FindObject(layout, gesture.Target!);
                    var before = EffectiveBounds(edits, obj);
                    var b = gesture.Bounds!;
                    var next = new Host.TemplateBounds { Left = b.Left, Top = b.Top, Width = b.Width, Height = b.Height };
                    if (!next.SameAs(before))
                    {
                        void Put(Host.TemplateBounds value)
                        {
                            var current = FindObject(layout, gesture.Target!);
                            if (value.SameAs(current.Bounds)) edits.Bounds.Remove(current.Id);
                            else edits.Bounds[current.Id] = value;
                        }
                        Put(next);
                        Record(() => { Put(before); return true; }, () => { Put(next); return true; });
                    }
                    break;
                }
                case "setDrawingStyle":
                {
                    var obj = FindObject(layout, gesture.Target!);
                    var baseline = obj.DrawingStyle!;
                    var before = edits.DrawingStyles.TryGetValue(obj.Id, out var pending) ? pending : baseline;
                    var next = new Host.TemplateDrawingStyle
                    {
                        Pattern = before.Pattern,
                        WidthTwips = gesture.WidthTwips!.Value,
                        Color = before.Color,
                        Fill = before.Fill
                    };
                    if (!next.SameAs(before))
                    {
                        void Put(Host.TemplateDrawingStyle value)
                        {
                            var current = FindObject(layout, gesture.Target!);
                            if (value.SameAs(current.DrawingStyle!)) edits.DrawingStyles.Remove(current.Id);
                            else edits.DrawingStyles[current.Id] = value;
                        }
                        Put(next);
                        Record(() => { Put(before); return true; }, () => { Put(next); return true; });
                    }
                    break;
                }
                case "captionSession":
                {
                    var obj = FindObject(layout, gesture.Target!);
                    string before = EffectiveCaption(edits, obj);
                    string after = before;
                    foreach (string typed in gesture.Inputs!)
                    {
                        after = typed;
                        if (after == obj.Text) edits.Labels.Remove(obj.Id);
                        else edits.Labels[obj.Id] = after;
                    }
                    if (gesture.Cancel)
                    {
                        after = before;
                        if (after == obj.Text) edits.Labels.Remove(obj.Id);
                        else edits.Labels[obj.Id] = after;
                    }
                    if (!string.Equals(after, before, StringComparison.Ordinal))
                    {
                        string sealedBefore = before, sealedAfter = after;
                        void Put(string value)
                        {
                            var current = FindObject(layout, gesture.Target!);
                            if (value == current.Text) edits.Labels.Remove(current.Id);
                            else edits.Labels[current.Id] = value;
                        }
                        Record(() => { Put(sealedBefore); return true; }, () => { Put(sealedAfter); return true; });
                    }
                    break;
                }
                case "setObjectFormat":
                {
                    var beforeBytes = bytes;
                    var beforeLayout = layout;
                    var beforeEdits = edits.Copy();
                    var obj = FindObject(layout, gesture.Target!);
                    var nextBytes = await WriteAsync(bytes, new Host.TemplateWrite
                    {
                        Revision = layout.Revision!,
                        Changes = edits,
                        SetObjectFormat = new Host.TemplateObjectFormat
                        {
                            Target = new Host.TemplateFormatTarget { Scope = "", Index = obj.FormatIndex!.Value },
                            Properties = gesture.Properties!.Select(p => new Host.TemplatePropertyEdit { Key = p.Key, Value = p.Value }).ToArray()
                        }
                    });
                    var nextLayout = await InspectAsync(nextBytes);
                    bytes = nextBytes;
                    layout = nextLayout;
                    edits = new Host.TemplateChanges { Revision = layout.Revision, WriteVersion = layout.WriteVersion };
                    Record(
                        () => { bytes = beforeBytes; layout = beforeLayout; edits = beforeEdits.Copy(); return true; },
                        () => { bytes = nextBytes; layout = nextLayout; edits = new Host.TemplateChanges { Revision = nextLayout.Revision, WriteVersion = nextLayout.WriteVersion }; return true; });
                    break;
                }
                case "deleteControl":
                {
                    var beforeBytes = bytes;
                    var beforeLayout = layout;
                    var beforeEdits = edits.Copy();
                    var obj = FindObject(layout, gesture.Target!);
                    var nextBytes = await WriteAsync(bytes, new Host.TemplateWrite
                    {
                        Revision = layout.Revision!,
                        Changes = edits,
                        DeleteControl = obj.Id
                    });
                    var nextLayout = await InspectAsync(nextBytes);
                    bytes = nextBytes;
                    layout = nextLayout;
                    edits = new Host.TemplateChanges { Revision = layout.Revision, WriteVersion = layout.WriteVersion };
                    Record(
                        () => { bytes = beforeBytes; layout = beforeLayout; edits = beforeEdits.Copy(); return true; },
                        () => { bytes = nextBytes; layout = nextLayout; edits = new Host.TemplateChanges { Revision = nextLayout.Revision, WriteVersion = nextLayout.WriteVersion }; return true; });
                    break;
                }
                default:
                    throw new InvalidOperationException($"Unknown gesture action: {gesture.Action}");
            }

            Assert.Equal(gesture.ExpectedSteps, recordedSteps - beforeSteps);
        }

        Assert.Equal(scenarios.ExpectedTotalSteps, recordedSteps);
        Assert.Null(TryFindObject(layout, "HistoryBox"));
        Assert.Equal("Part 1 and 2", EffectiveCaption(edits, FindObject(layout, "Text1")));

        // Undo every recorded step and verify exact count and state restoration.
        int undoCount = 0;
        while (history.Step(redo: false) == Host.HistoryStep.Applied) undoCount++;
        Assert.Equal(scenarios.ExpectedTotalSteps, undoCount);
        Assert.Null(TryFindObject(layout, "HistoryBox"));
        Assert.Equal(0, edits.Count);

        // Redo every recorded step and verify final state returns cleanly.
        int redoCount = 0;
        while (history.Step(redo: true) == Host.HistoryStep.Applied) redoCount++;
        Assert.Equal(scenarios.ExpectedTotalSteps, redoCount);
        Assert.Null(TryFindObject(layout, "HistoryBox"));
        Assert.Equal("Part 1 and 2", EffectiveCaption(edits, FindObject(layout, "Text1")));
    }

    [Fact]
    public void DocumentedEditorHistoryDivergencesMatchCurrentHostSources()
    {
        var scenarios = LoadScenarios();
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        Assert.True(File.Exists(Path.Combine(repoRoot, "RptStudio.slnx")), $"Expected repo root at {repoRoot}.");

        foreach (var divergence in scenarios.Divergences)
        {
            string relative = divergence.VisualStudioFile ?? divergence.WebFile
                ?? throw new InvalidDataException($"Divergence {divergence.Id} has no source file.");
            string fullPath = Path.Combine(repoRoot, relative);
            Assert.True(File.Exists(fullPath), $"Missing source file for divergence {divergence.Id}: {relative}");
            string source = File.ReadAllText(fullPath);
            Assert.Contains(divergence.Marker, source);
        }

        // Guard against undocumented ClearGroupHistory call sites appearing in Visual Studio.
        var vsDir = Path.Combine(repoRoot, "src", "RptStudio.VisualStudio");
        var actualClearCalls = Directory.GetFiles(vsDir, "*.cs")
            .Select(path => (
                File: Path.GetRelativePath(repoRoot, path).Replace('\\', '/'),
                Count: CountOccurrences(File.ReadAllText(path), "ClearGroupHistory();")))
            .Where(entry => entry.Count > 0 && entry.File != "src/RptStudio.VisualStudio/TemplateView.cs")
            .OrderBy(entry => entry.File, StringComparer.Ordinal)
            .ToArray();

        var documentedClearCalls = scenarios.Divergences
            .Where(d => d.VisualStudio == "clears history")
            .GroupBy(d => d.VisualStudioFile!, StringComparer.Ordinal)
            .Select(group => (File: group.Key, Count: group.Sum(d => d.VisualStudioClearCalls ?? 1)))
            .OrderBy(entry => entry.File, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(documentedClearCalls, actualClearCalls);
    }

    private static int CountOccurrences(string text, string value)
    {
        int count = 0, index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }
        return count;
    }
}
