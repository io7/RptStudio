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
        (run.Field == null ? run.Text : "[" + run.Field + "]") + (run.Font.Bold ? "*" : "") + (run.Element == null ? "" : "#" + run.Element) + (run.Copy ? "~" : "")))).ToArray();

    [Theory, MemberData(nameof(Scenarios))]
    public void TheDraftGivesTheSameTextAsTheWebEditors(string name)
    {
        var scenario = Fixture.GetProperty("scenarios").EnumerateArray().Single(s => s.GetProperty("name").GetString() == name);
        var draft = Draft();
        TemplateTextClip? cut = null;
        foreach (var step in scenario.GetProperty("steps").EnumerateArray())
        {
            var at = step.TryGetProperty("at", out var range) ? new TextObjectDraft.Range(range[0].GetInt32(), range[1].GetInt32()) : default;
            if (step.TryGetProperty("type", out var typed))
                draft.Replace(at.Start, at.End, draft.TextItems(typed.GetString()!, at.Start), at, step.TryGetProperty("typing", out _));
            if (step.TryGetProperty("field", out var field))
                draft.Replace(at.Start, at.End, [new() { Field = field.GetString(), Kind = "Database", Style = draft.StyleAt(at.Start) }], at);
            if (step.TryGetProperty("copy", out var copy))
                draft.Replace(at.Start, at.End, draft.Paste(Clip(draft.Copy(copy[0].GetInt32(), copy[1].GetInt32())), at, [], out _), at);
            if (step.TryGetProperty("cut", out range))
            {
                at = new(range[0].GetInt32(), range[1].GetInt32());
                cut = Clip(draft.Copy(at.Start, at.End, cut: true));
                draft.Replace(at.Start, at.End, [], at);
            }
            if (step.TryGetProperty("paste", out range))
            {
                at = new(range[0].GetInt32(), range[1].GetInt32());
                draft.Replace(at.Start, at.End, draft.Paste(cut!, at, [], out _), at);
            }
            if (step.TryGetProperty("bold", out var bold)) draft.Format(at, style => style.With(bold: bold.GetBoolean()));
            if (step.TryGetProperty("undo", out var undo)) for (int i = 0; i < undo.GetInt32(); i++) Assert.NotNull(draft.Undo(new(1, 1)));
            if (step.TryGetProperty("redo", out var redo)) for (int i = 0; i < redo.GetInt32(); i++) Assert.NotNull(draft.Redo(new(1, 1)));
        }
        Assert.Equal(scenario.GetProperty("expected").EnumerateArray().Select(e => e.GetString()), Show(draft.Paragraphs()));
    }

    // What the clipboard keeps, also for another Visual Studio.
    private static TemplateTextClip Clip(TemplateTextClip clip) => EngineJson.Deserialize<TemplateTextClip>(EngineJson.Serialize(clip));

    [Fact]
    public void AFieldCopiedToAnotherTextStaysAFieldOrStaysOut()
    {
        var from = Draft();
        var to = Draft();
        to.Replace(1, to.End, [], new(1, to.End));
        var clip = Clip(from.Copy(3, from.End));
        Assert.Empty(to.Paste(Clip(from.Copy(6, 7)), new(1, 1), [], out var missing));
        Assert.Equal(["customer.name"], missing);
        TemplateFieldChoice[] fields = [new() { Kind = "Database", Source = "customer.name" }, new() { Kind = "Formula", Source = "@Limit" }];
        to.Replace(1, 1, to.Paste(clip, new(1, 1), fields, out missing), new(1, 1));
        Assert.Empty(missing);
        // The other text has its own stored runs, so nothing points to those of the first.
        Assert.Equal(["0: ar *|[customer.name]|, terms:", "0: [@Limit]"], Show(to.Paragraphs()));
        Assert.Equal(["Database", "Formula"], to.Paragraphs().SelectMany(p => p.Runs).Where(r => r.Field != null).Select(r => r.FieldKind));
    }

    // An input method writes in the box itself and can replace its text while it does.
    [Fact]
    public void TextOfAnInputMethodIsOneStepInTheChosenStyle()
    {
        var draft = Draft();
        var red = draft.StyleAt(9).With(color: "#FF0000");
        foreach (string text in new[] { "a", "ab", "\u3042" })
        {
            var box = Draft().Items.ToList();
            box.InsertRange(9, text.Select(c => new TextObjectDraft.Item { Char = c, Style = draft.StyleAt(9) }));
            draft.Adopt(box, new(9, 9), red);
        }
        Assert.Equal(["0: Dear *#0|[customer.name]#1|, #2|\u3042|terms:#2", "1: [@Limit]#3"], Show(draft.Paragraphs()));
        Assert.Equal("#FF0000", draft.Paragraphs()[0].Runs[3].Color);
        Assert.NotNull(draft.Undo(new(1, 1)));
        Assert.Null(draft.Undo(new(1, 1)));
        Assert.Equal(Show(Draft().Paragraphs()), Show(draft.Paragraphs()));
    }

    // The same letter follows. Only the place where the input method started tells which one is new.
    [Fact]
    public void ALetterOfAnInputMethodBeforeTheSameLetterGetsTheChosenStyle()
    {
        var draft = Draft();
        var red = draft.StyleAt(3).With(color: "#FF0000");
        var box = draft.Items.ToList();
        box.Insert(3, new() { Char = 'a', Style = draft.StyleAt(3) });
        draft.Adopt(box, new(3, 3), red, from: 3);
        Assert.Equal(["0: De*#0|a*|ar *#0|[customer.name]#1|, terms:#2", "1: [@Limit]#3"], Show(draft.Paragraphs()));
        // The box did not change after that.
        draft.Adopt(draft.Items.ToList(), new(4, 4), red, from: 3);
        Assert.NotNull(draft.Undo(new(1, 1)));
        Assert.Null(draft.Undo(new(1, 1)));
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
