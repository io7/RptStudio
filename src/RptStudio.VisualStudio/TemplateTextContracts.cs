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
}

[DataContract]
internal sealed class TemplateTextParagraph
{
    [DataMember(EmitDefaultValue = false)] public int? Source { get; set; }
    [DataMember] public TemplateTextRun[] Runs { get; set; } = Array.Empty<TemplateTextRun>();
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
