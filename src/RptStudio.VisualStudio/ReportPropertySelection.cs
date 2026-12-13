using System;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;

namespace RptStudio.VisualStudio;

[ComVisible(true)]
public sealed class ReportPropertySelection : CustomTypeDescriptor
{
    private readonly string name;
    private readonly string kind;
    private readonly PropertyDescriptorCollection properties;

    internal ReportPropertySelection(TemplatePropertySheet sheet, bool readOnly, Action<TemplatePropertyEdit> apply)
    {
        name = sheet.Name;
        kind = sheet.Properties.FirstOrDefault(p => p.Key == "ObjectType")?.Value ??
            (sheet.Properties.Any(p => p.Key == "ObjectCount") ? "Section" : "Report");
        bool growOff = sheet.Properties.Any(p => p.Key == "CanGrow" && p.Value == "false");
        properties = new PropertyDescriptorCollection(sheet.Properties.Select(p =>
            (PropertyDescriptor)new Entry(p, readOnly || p.Key == "MaxLines" && growOff, apply)).ToArray(), true);
    }

    public override string GetComponentName() => name;
    public override string GetClassName() => kind;
    public override string ToString() => name;
    public override object GetPropertyOwner(PropertyDescriptor? pd) => this;
    public override PropertyDescriptorCollection GetProperties() => properties;
    public override PropertyDescriptorCollection GetProperties(Attribute[]? attributes) => properties;

    private sealed class Choices(TemplateFormatChoice[] choices) : StringConverter
    {
        public override bool GetStandardValuesSupported(ITypeDescriptorContext? context) => true;
        public override bool GetStandardValuesExclusive(ITypeDescriptorContext? context) => true;
        public override StandardValuesCollection GetStandardValues(ITypeDescriptorContext? context) => new(choices.Select(choice => choice.Label).ToArray());
    }

    private sealed class Entry(TemplateProperty property, bool readOnly, Action<TemplatePropertyEdit> apply)
        : PropertyDescriptor(property.Key, Array.Empty<Attribute>())
    {
        public override string DisplayName => property.Label;
        public override string Category => property.Tab;
        public override string Description => !string.IsNullOrEmpty(property.Formula) ? property.Syntax + " formula: " + property.Formula :
            property.ResultType != null ? "Use the Format Editor to set a conditional formula." :
            property.Key is "AreaNewPageBefore" or "AreaNewPageAfter" ? property.Value ?? "" : "";
        public override Type ComponentType => typeof(ReportPropertySelection);
        public override Type PropertyType => property.Input == "boolean" ? typeof(bool) : typeof(string);
        public override TypeConverter Converter => property.Choices is { Length: > 0 } choices ? new Choices(choices) : base.Converter;
        public override bool IsReadOnly => readOnly || property.Input == "readonly" || property.Value == null;
        public override object? GetValue(object? component)
        {
            if (PropertyType == typeof(bool)) return property.Value == "true";
            return property.Choices?.FirstOrDefault(c => c.Value == property.Value)?.Label ?? property.Value ?? property.Formula;
        }
        public override void SetValue(object? component, object? value)
        {
            if (IsReadOnly) throw new InvalidOperationException("This property is read-only.");
            string text = value is bool flag ? (flag ? "true" : "false") : value as string ?? "";
            string stored = property.Choices?.FirstOrDefault(c => c.Label == text)?.Value ?? text;
            if (stored == property.Value) return;
            apply(new TemplatePropertyEdit { Key = property.Key, Value = stored });
            property.Value = stored;
            OnValueChanged(component, EventArgs.Empty);
        }
        public override bool CanResetValue(object component) => false;
        public override void ResetValue(object component) { }
        public override bool ShouldSerializeValue(object component) => false;
    }
}
