namespace RptStudio.Core;

/// <summary>
/// Text in one style, or one embedded field, in a paragraph of a text object. Element is the index of
/// the stored element that the run comes from. The run keeps everything that the element stores and the
/// editors do not show: the number or date format of a field, its conditional font formulas, the
/// character spacing of a literal. Several literal runs can come from one element after a split.
/// </summary>
public sealed record TextContentRun(string Text, ReportFont Font)
{
    public int? Element { get; init; }
    /// <summary>#RRGGBB, or empty for a run without a stored color.</summary>
    public string? Color { get; init; }
    /// <summary>The name of an embedded field, without braces. Null for literal text.</summary>
    public string? Field { get; init; }
    /// <summary>Where a new field comes from: Database, Formula, Special or Group name. A stored field has none.</summary>
    public string? FieldKind { get; init; }
    /// <summary>A second placing of a stored field. The conditional formulas stay with the first one.</summary>
    public bool Copy { get; init; }
}

/// <summary>Source is the stored paragraph whose alignment, indents and line spacing this one has.</summary>
public sealed record TextContentParagraph(IReadOnlyList<TextContentRun> Runs)
{
    public int? Source { get; init; }
}

/// <summary>The whole content of the text object at a format index, as the editors show it.</summary>
public sealed record TextContentChange(string Scope, int Index, IReadOnlyList<TextContentParagraph> Paragraphs);

public sealed record TextContentTarget(string Scope, int Index);

/// <summary>A text object as Edit Text Object opens it, with the fields that can be inserted.</summary>
public sealed record TextContentEditor(string Name, IReadOnlyList<TextContentParagraph> Paragraphs, IReadOnlyList<ReportFieldChoice> Fields);

public sealed partial class ReportDocument
{
    /// <summary>The longest text that Edit Text Object opens or writes, line breaks included.</summary>
    public const int MaxTextLength = NativeTextContent.MaxLength;

    /// <summary>The runs of a text object. Throws with the reason when RptStudio cannot show all of them.</summary>
    public TextContentEditor InspectText(TextContentTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var (part, layout) = WritableScope(target.Scope);
        var content = NativeTextContent.Read(part, target.Index);
        return new(content.Control.Name, content.Paragraphs, NativeTextContent.Fields(part, layout, SectionOf(layout, content.Control)));
    }

    /// <summary>Replace the content of a text object. Every run that did not change keeps its stored bytes.</summary>
    public byte[] SetTextContent(TextContentChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var (part, layout) = WritableScope(change.Scope);
        var content = NativeTextContent.Read(part, change.Index);
        var paragraphs = content.Normalize(change.Paragraphs);
        if (content.Matches(paragraphs)) return (byte[])original.Clone();
        foreach (var run in paragraphs.SelectMany(p => p.Runs).Where(r => r is { Element: null, Field: not null }))
        {
            var field = NativeTextContent.Resolve(part, layout, SectionOf(layout, content.Control), run).Field;
            if (field.Declaration is not { } pending) continue;
            // The report has the column but no declaration for it yet. Add that first: the declaration comes
            // before the sections, so the text object keeps its index and its elements.
            var declared = part.DatabaseFields.AppendDeclaration(part.Payload, field.Slot, NativeControlWriter.DatabaseDeclaration(pending),
                part.Records[content.Control.Start].StreamOffset);
            return Open(WriteContents(part, ContentsCodec.Encode(declared, part.Envelope))).SetTextContent(change);
        }
        return WriteContents(part, ContentsCodec.Encode(content.Write(part, layout, paragraphs, SectionOf(layout, content.Control)), part.Envelope));
    }

    private static LayoutSection? SectionOf(ReportLayout layout, ControlRecord control) =>
        layout.Sections.FirstOrDefault(s => s.FileIndex == control.Section);
}
