using System;
using System.Linq;
using System.Runtime.Serialization;

namespace RptStudio.VisualStudio;

// The engine's parameter contract (RptStudio.Core.ParameterDefinition). Values are invariant text:
// 1.5, true, 2024-01-15, 08:30:00 and 2024-01-15T08:30:00. The engine rejects null text, so the
// strings start empty.
[DataContract]
internal sealed class TemplateParameterValue
{
    [DataMember] public string Value { get; set; } = "";
    [DataMember(EmitDefaultValue = false)] public string? Description { get; set; }
}

[DataContract]
internal sealed class TemplateParameterDefinition
{
    [DataMember] public string Name { get; set; } = "";
    [DataMember] public string Type { get; set; } = "String";
    [DataMember] public string PromptText { get; set; } = "";
    [DataMember] public bool DescriptionOnly { get; set; }
    [DataMember] public bool Optional { get; set; }
    [DataMember] public bool AllowCustomValues { get; set; } = true;
    [DataMember] public bool AllowMultipleValues { get; set; }
    [DataMember] public string ValueKind { get; set; } = "Discrete";
    [DataMember] public TemplateParameterValue[] Values { get; set; } = Array.Empty<TemplateParameterValue>();
    [DataMember(EmitDefaultValue = false)] public string? DefaultValue { get; set; }
    [DataMember(EmitDefaultValue = false)] public int? MinLength { get; set; }
    [DataMember(EmitDefaultValue = false)] public int? MaxLength { get; set; }
    [DataMember] public string EditMask { get; set; } = "";
    [DataMember(EmitDefaultValue = false)] public string? MinValue { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? MaxValue { get; set; }
    [DataMember] public string ShowOnPanel { get; set; } = "None";

    internal bool SameAs(TemplateParameterDefinition other) =>
        Name == other.Name && Type == other.Type && (PromptText ?? "") == (other.PromptText ?? "") && DescriptionOnly == other.DescriptionOnly &&
        Optional == other.Optional && AllowCustomValues == other.AllowCustomValues && AllowMultipleValues == other.AllowMultipleValues &&
        ValueKind == other.ValueKind && DefaultValue == other.DefaultValue && MinLength == other.MinLength && MaxLength == other.MaxLength &&
        (EditMask ?? "") == (other.EditMask ?? "") && MinValue == other.MinValue && MaxValue == other.MaxValue && ShowOnPanel == other.ShowOnPanel &&
        (Values ?? Array.Empty<TemplateParameterValue>()).Select(v => (v.Value, v.Description))
            .SequenceEqual((other.Values ?? Array.Empty<TemplateParameterValue>()).Select(v => (v.Value, v.Description)));
}

// An authored parameter as the layout lists it, with what Field Explorer may do with it.
[DataContract]
internal sealed class TemplateParameterInfo
{
    [DataMember] public TemplateParameterDefinition Definition { get; set; } = new();
    [DataMember] public bool CanEdit { get; set; }
    [DataMember] public bool CanRename { get; set; }
    [DataMember] public bool CanDelete { get; set; }
    [DataMember] public string? ReadOnlyReason { get; set; }
    [DataMember] public string? StoredDefaultsNotice { get; set; }
    [DataMember] public string? Restriction { get; set; }
    [DataMember] public string[]? Uses { get; set; }
    [DataMember] public int PlacedCount { get; set; }
}

// One Field Explorer command: Create, Edit, Rename or Delete in one report scope.
[DataContract]
internal sealed class TemplateParameterChange
{
    [DataMember] public string Scope { get; set; } = "";
    [DataMember] public string Action { get; set; } = "";
    [DataMember(EmitDefaultValue = false)] public string? Name { get; set; }
    [DataMember(EmitDefaultValue = false)] public TemplateParameterDefinition? Definition { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? NewName { get; set; }
}
