using System;
using System.Runtime.Serialization;

namespace RptStudio.VisualStudio;

[DataContract]
internal sealed class TemplateTextTarget
{
    [DataMember] public string Scope { get; set; } = "";
    [DataMember] public int Index { get; set; }
}

[DataContract]
internal sealed class TemplateTextRun
{
    [DataMember] public string Text { get; set; } = "";
    [DataMember] public TemplateFont Font { get; set; } = new();
    [DataMember(EmitDefaultValue = false)] public int? Element { get; set; }
    [DataMember] public string? Color { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? Field { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? FieldKind { get; set; }
    [DataMember(EmitDefaultValue = false)] public bool Copy { get; set; }
}

[DataContract]
internal sealed class TemplateTextParagraph
{
    [DataMember(EmitDefaultValue = false)] public int? Source { get; set; }
    [DataMember] public TemplateTextRun[] Runs { get; set; } = Array.Empty<TemplateTextRun>();
}

// Copied text on the clipboard. StartsLine is false when the first line continues one that was not copied whole.
[DataContract]
internal sealed class TemplateTextClip
{
    [DataMember] public string Draft { get; set; } = "";
    [DataMember] public bool StartsLine { get; set; }
    // A field that was cut is the original when it is pasted, with its conditional formulas.
    [DataMember] public bool Cut { get; set; }
    [DataMember] public TemplateTextParagraph[] Paragraphs { get; set; } = Array.Empty<TemplateTextParagraph>();
}

[DataContract]
internal sealed class TemplateTextContent
{
    [DataMember] public string Scope { get; set; } = "";
    [DataMember] public int Index { get; set; }
    [DataMember] public TemplateTextParagraph[] Paragraphs { get; set; } = Array.Empty<TemplateTextParagraph>();
}

[DataContract]
internal sealed class TemplateTextEditor
{
    [DataMember] public string Name { get; set; } = "";
    [DataMember] public TemplateTextParagraph[] Paragraphs { get; set; } = Array.Empty<TemplateTextParagraph>();
    [DataMember] public TemplateFieldChoice[] Fields { get; set; } = Array.Empty<TemplateFieldChoice>();
}
