namespace RptStudio.Core;

public sealed partial class ReportDocument
{
    private sealed record CaptionSetting(string Key, string Label, string PrivatePrefix)
    {
        internal NativeSubreportFormat.Reference? Reference(NativeSubreportFormat format) =>
            Key == "OnDemandCaption" ? format.Caption : format.TabCaption;
    }

    private static readonly CaptionSetting[] CaptionSettings = [
        new("OnDemandCaption", "On-demand subreport caption", "Subreport_Caption_"),
        new("PreviewTabCaption", "Subreport preview tab caption", "Subreport_Tab_")
    ];

    private static FormatProperty? SubreportCaptionProperty(ReportDefinitionPart part, NativeSubreportFormat format, CaptionSetting setting)
    {
        if (setting.Reference(format) is not { } site) return null;
        var script = site.Resolve(part);
        bool writable = site.Empty ? ReportScripts.Pool(part) is { Count: < short.MaxValue } : script?.ResultCode == 11;
        return new(setting.Key, "Subreport", setting.Label, writable ? null : site.Name,
            writable ? "formula" : "readonly", null, writable ? "String" : null, script?.Text,
            script?.Syntax) { DefaultValuesForNulls = writable ? script == null ? false : script.DefaultValuesForNulls : null };
    }

    private ReportDocument ChangeSubreportCaption(FormatTarget target, PropertyEdit edit, CaptionSetting setting)
    {
        var (part, _) = WritableScope(target.Scope);
        NativeSubreportFormat Placement(ReportDefinitionPart owner) =>
            owner.Controls.ElementAtOrDefault(target.Index) is { } control &&
            NativeSubreportFormat.Read(owner, control) is { } format && setting.Reference(format) != null ? format :
                throw new ArgumentException("Select a subreport with a stored caption reference.");
        var format = Placement(part);
        var site = setting.Reference(format)!;
        var old = site.Resolve(part);
        string? source = edit.Formula ?? (edit.DefaultValuesForNulls.HasValue ? old?.Text : null);
        if (edit.Value != null || source == null || !site.Empty && old?.ResultCode != 11)
            throw new ArgumentException("This subreport caption cannot be edited as a string formula.");
        bool clear = string.IsNullOrWhiteSpace(source);
        string syntax = edit.Syntax ?? (old?.Basic == true ? "Basic" : "Crystal");
        if (clear && site.Empty || !clear && old != null && edit.Matches(old, source, syntax)) return this;

        var uses = NativeConditions.CountUses(part.Records);
        // Public formula fields can have callers throughout the design. Editing this placement
        // detaches from them. Only reuse a private caption with no other consumers.
        bool Private(NativeFormula f, int expectedUses)
        {
            string prefix = setting.PrivatePrefix + f.Ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (f.Purpose != 6 || !f.Name.StartsWith(prefix, StringComparison.Ordinal) ||
                f.Name.AsSpan(prefix.Length).IndexOfAnyExcept('_') >= 0 || uses.GetValueOrDefault(f.Ordinal) != expectedUses) return false;
            string reference = "@" + f.Name;
            return !part.Controls.Any(c => string.Equals(c.Reference, reference, StringComparison.OrdinalIgnoreCase)) &&
                !part.Formulas.Concat(part.CustomFunctions).OfType<NativeFormula>().SelectMany(s => s.Dependencies)
                    .Any(d => d.Name.Equals(reference, StringComparison.OrdinalIgnoreCase)) &&
                !part.Records.Any(r => r.Tag == 262 && reference.Equals(r.ReadMutf8String(2, out _), StringComparison.OrdinalIgnoreCase));
        }
        if (clear)
        {
            var detached = Open(WriteContents(part, format.WithReference(part, site, "", -1)));
            return old != null && Private(old, 1) ? detached.EmptyFormattingFormula(target.Scope, old.Ordinal) : detached;
        }
        var writable = old != null && Private(old, 1) ? old : part.Formulas.OfType<NativeFormula>()
            .FirstOrDefault(f => f.Text.Length == 0 && f.DefaultValuesForNulls.HasValue && Private(f, 0));
        int ordinal = writable?.Ordinal ?? ReportScripts.Pool(part)?.Count ?? throw new ArgumentException("This report cannot accept a new caption formula.");
        if (ordinal >= short.MaxValue) throw new ArgumentException("The native formula pool is full.");
        string name = writable?.Name ?? setting.PrivatePrefix + ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (writable == null)
            while (part.Formulas.Concat(part.CustomFunctions).OfType<NativeFormula>().Any(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) name += "_";
        var change = new ScriptChange(target.Scope, name, syntax, "String", source)
            { Ordinal = writable?.Ordinal, Kind = "Formatting", DefaultValuesForNulls = edit.NullModeFor(old, writable) };
        var updated = Open(WriteContents(part, ReportScripts.Write(part, change, formatProperty: true, sourceTemplate: old)));
        if (old?.Ordinal == ordinal) return updated;
        (part, _) = updated.WritableScope(target.Scope);
        format = Placement(part);
        return Open(updated.WriteContents(part, format.WithReference(part, setting.Reference(format)!, name, ordinal)));
    }

    private ReportDocument EmptyFormattingFormula(string scope, int ordinal)
    {
        var (part, _) = WritableScope(scope);
        var orphan = part.Formulas[ordinal]!;
        using var stream = new MemoryStream();
        stream.Write(part.Payload.AsSpan(0, orphan.Wrapper.StreamOffset));
        orphan.Write(stream, part.Payload, "", []);
        stream.Write(part.Payload.AsSpan(orphan.End));
        return Open(WriteContents(part, ContentsCodec.Encode(stream.ToArray(), part.Envelope)));
    }
}

