using System.Text.Json;
using RptStudio.Core;
using RptStudio.VisualStudio;
using Xunit;

namespace RptStudio.Tests;

// Edit Text Object in Visual Studio edits a text as the web editors do (test/text-draft.test.cjs).
public sealed class TextObjectDraftTests
{
    private static readonly JsonElement Fixture = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "text-draft-scenarios.json"))).RootElement;
    public static TheoryData<string> Scenarios => [.. Fixture.GetProperty("scenarios").EnumerateArray().Select(s => s.GetProperty("name").GetString()!)];

    // The engine writes the same text to Visual Studio with its own property names.
    private static TextObjectDraft Draft() => new(EngineJson.Deserialize<TemplateTextParagraph[]>(JsonSerializer.SerializeToUtf8Bytes(
        Fixture.GetProperty("paragraphs").Deserialize<TextContentParagraph[]>(JsonSerializerOptions.Web), JsonSerializerOptions.Default)));
    private static string[] Show(TemplateTextParagraph[] lines) => lines.Select(line => line.Source + ": " + string.Join("|", line.Runs.Select(run =>
        (run.Field == null ? run.Text : "[" + run.Field + "]") + (run.Font.Bold ? "*" : "") + (run.Element == null ? "" : "#" + run.Element)))).ToArray();

    [Theory, MemberData(nameof(Scenarios))]
    public void TheDraftGivesTheSameTextAsTheWebEditors(string name)
    {
        var scenario = Fixture.GetProperty("scenarios").EnumerateArray().Single(s => s.GetProperty("name").GetString() == name);
        var draft = Draft();
        foreach (var step in scenario.GetProperty("steps").EnumerateArray())
        {
            var at = step.TryGetProperty("at", out var range) ? new TextObjectDraft.Range(range[0].GetInt32(), range[1].GetInt32()) : default;
            if (step.TryGetProperty("type", out var typed))
                draft.Replace(at.Start, at.End, draft.TextItems(typed.GetString()!, at.Start), at, step.TryGetProperty("typing", out _));
            if (step.TryGetProperty("field", out var field))
                draft.Replace(at.Start, at.End, [new() { Field = field.GetString(), Kind = "Database", Style = draft.StyleAt(at.Start) }], at);
            if (step.TryGetProperty("bold", out var bold)) draft.Format(at, style => style.With(bold: bold.GetBoolean()));
            if (step.TryGetProperty("undo", out var undo)) for (int i = 0; i < undo.GetInt32(); i++) Assert.NotNull(draft.Undo(new(1, 1)));
            if (step.TryGetProperty("redo", out var redo)) for (int i = 0; i < redo.GetInt32(); i++) Assert.NotNull(draft.Redo(new(1, 1)));
        }
        Assert.Equal(scenario.GetProperty("expected").EnumerateArray().Select(e => e.GetString()), Show(draft.Paragraphs()));
    }

    [Fact]
    public void BackspaceAndDeletePassOneLetterAWordOrAField()
    {
        var draft = Draft();
        Assert.Equal((5, 6, 7), (draft.Neighbor(6, -1), draft.Neighbor(7, -1), draft.Neighbor(6, 1)));
        Assert.Equal((1, 1), (draft.Neighbor(1, -1), draft.Neighbor(6, -1, word: true)));
        Assert.Equal((draft.End, 6), (draft.Neighbor(draft.End, 1), draft.Neighbor(1, 1, word: true)));
        // A letter with a separate accent is one letter.
        int end = draft.Replace(1, 1, draft.TextItems("ae\u0301", 1), new(1, 1));
        Assert.Equal(2, draft.Neighbor(end, -1));
        Assert.Equal(end, draft.Neighbor(2, 1));
    }

    [Fact]
    public void AnUnchangedTextIsTheSameAndAChangedOneIsNot()
    {
        var draft = Draft();
        var stored = draft.Paragraphs();
        Assert.True(TextObjectDraft.Same(stored, Draft().Paragraphs()));
        Assert.Equal("Dear {customer.name}, terms:\r\n{@Limit}", draft.Text(1, draft.End));
        draft.Format(new(1, 3), style => style.With(color: "#FF0000"));
        Assert.False(TextObjectDraft.Same(stored, draft.Paragraphs()));
        Assert.Equal([("De", "#FF0000"), ("ar ", "#000000")], draft.Paragraphs()[0].Runs.Take(2).Select(r => (r.Text, r.Color!)));
        draft.Undo(new(1, 1));
        Assert.True(TextObjectDraft.Same(stored, draft.Paragraphs()));
    }
}
