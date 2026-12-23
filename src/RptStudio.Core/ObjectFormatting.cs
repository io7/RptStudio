using System.Globalization;
using static RptStudio.Core.FormatProperties;
using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Core;

internal sealed class ObjectFormatting
{
    internal sealed record Entry(PropertySpec Spec, Block? Block, FormatProperty Property, NativeFormula? Stored)
    {
        internal Block[]? ParagraphBlocks { get; init; }
        internal FontRecord? ElementFont { get; init; }
    }
    internal ControlRecord Control { get; }
    internal List<Entry> Entries { get; } = [];
    // edges keeps a box's edge rows while one change makes its mixed edges even and then uneven again.
    internal ObjectFormatting(ReportDefinitionPart part, int index, bool edges = false)
    {
        Control = part.Controls.ElementAtOrDefault(index) ?? throw new ArgumentException("Select an object in this report.");
        var control = Control;
        bool text = control.Kind is "Text" or "Field" or "Field heading";
        byte? type = part.FieldType(control);
        var records = control.FormatRecords(part.Records).ToLookup(r => r.Tag);
        Block[] ReadBlocks(int tag)
        {
            var group = records[tag].ToArray();
            // A scalar field stores Currency first and Number second.
            if (tag == 249 && group.Length == 2) group = [group[type == 7 ? 0 : 1]];
            if (control.Caption is { Count: > 1 } caption && tag is 192 or 257)
            {
                if (group.Length != caption.Count || group.Any(r => r.StreamOffset < caption.Start || r.StreamOffset >= caption.End)) return [];
            }
            else if (group.Length > 1) return [];
            if (group.Length == 0 && tag is 253 or 237 && NativePictureFormat.InsertAt(part, control, tag) is int at &&
                Block.Read(NativeControlWriter.PictureFormatTemplate(tag), at, 0) is { } template) return [template];
            var decoded = new Block[group.Length];
            for (int i = 0; i < group.Length; i++)
            {
                if (Block.Read(part, group[i]) is not { } block) return [];
                decoded[i] = block;
            }
            return decoded;
        }
        var blocks = Specs.Select(s => s.Tag).Distinct().ToDictionary(tag => tag, ReadBlocks);
        bool canCreate = ReportScripts.Pool(part) is { Count: < short.MaxValue };
        foreach (var spec in Specs)
        {
            if (spec.Key == "MaxLines" && control.TextMaxLines is int textLimit)
            {
                Entries.Add(new(spec, null, new(spec.Key, spec.Tab, spec.Label, textLimit.ToString(CultureInfo.InvariantCulture),
                    spec.Input, null, null, null, null), null));
                continue;
            }
            var parts = blocks[spec.Tag];
            if (parts.Length == 0) continue;
            if (parts.Length > 1)
            {
                if (ParagraphEntry(spec, parts, control) is { } repeated) Entries.Add(repeated);
                continue;
            }
            var block = parts[0];
            if (spec.Tag == 251 && type != 11 && !(spec.Key == "MaxLines" && control.Kind == "Field") || spec.Tag == 249 && type is not <= 7 ||
                spec.Tag == 239 && type != 8 || spec.Tag == 243 && type is not (9 or 15) ||
                spec.Tag == 247 && type is not (10 or 15) || spec.Tag == 245 && type != 15 ||
                spec.Key == "DisplayString" && control.Kind != "Field" ||
                !text && spec.Key is ("Alignment" or "VerticalAlignment" or "Rotation" or "TightHorizontal")) continue;
            if (!text && spec.Key == "CanGrow")
            {
                if (control.Kind != "Subreport" || !NativeSubreportFormat.HasStaticCanGrow(block)) continue;
                // Only the saved checkbox is supported on a subreport placement.
                var fixedSetting = spec with { Slot = -1, Result = null };
                if (Describe(part, fixedSetting, block, false, spec.Tab) is { } grow) Entries.Add(grow);
                continue;
            }
            string? fallback = spec.Tag == 257 && spec.Field < 0 && control.UniformFont is { } font ? FontValue(font, spec.Key) : null;
            if (Describe(part, spec, block, canCreate, spec.Tab == "Field" ? FieldTab(type) : spec.Tab, fallback) is not { } entry) continue;
            if (spec.Key == "HyperlinkType" && entry.Property.Choices is { } choices)
            {
                var available = choices.Where(c => c.Value is not ("4" or "5") || control.Kind == "Field" && type == 11).ToList();
                if (entry.Property.Value == "3") available.Add(new("3", "A File (Crystal report)"));
                var value = entry.Property.Value == "6" && control.LinkFormat?.Type == "2" ? "2" : entry.Property.Value;
                entry = entry with { Property = entry.Property with { Value = value, Choices = available } };
            }
            if (control.Kind is "Line" or "Box")
            {
                if (DrawingEntry(control, entry, edges) is not { } drawing) continue;
                entry = drawing;
            }
            Entries.Add(entry);
        }
    }

    // A line or box keeps its style in its border record (NativeDrawingStyle), and the Line and Box tabs
    // edit it. Its Border tab offers only what the print draws: the colour, and a box's fill and shadow.
    // A box's pattern is in all four edges and a line's in the one edge for its orientation, so an edge
    // edited on its own makes a style that neither the print nor the Line or Box tab reads. Only the top
    // edge of such a box prints, and SAP's print of it is not on file. The print reads no formula on these
    // rows, so none can be added; a stored one stays shown, so it can be read and removed.
    private static Entry? DrawingEntry(ControlRecord control, Entry entry, bool edges)
    {
        string key = entry.Spec.Key;
        bool stored = entry.Stored != null;
        bool edge = entry.Spec.Tag == 237 && key.EndsWith("Line", StringComparison.Ordinal);
        if (!stored && (edge && control.Drawing != null && !edges || control.Kind == "Line" && key is "BackColor" or "DropShadow" ||
            key is "DeltaX" or "DeltaWidth")) return null;
        if (stored || !(edge || key is "BorderColor" or "BackColor" or "DropShadow")) return entry;
        return entry with { Property = entry.Property with { ResultType = null, DefaultValuesForNulls = null } };
    }

    private static Entry? ParagraphEntry(PropertySpec spec, Block[] blocks, ControlRecord control)
    {
        // Group only the one literal run per paragraph recognized by PlainCaption.
        // Native conditional font slots are independent of these literal settings.
        bool face = spec.Tag == 257 && spec.Field < 0;
        if (face && control.Fonts.Count != blocks.Length) return null;
        string? first = null;
        bool mixed = false;
        for (int i = 0; i < blocks.Length; i++)
        {
            string? value = face ? FontValue(control.Fonts[i].Format, spec.Key) : blocks[i].Cells.ElementAtOrDefault(spec.Field)?.Value;
            if (value == null) return null;
            first ??= value;
            mixed |= value != first;
        }
        return new(spec, blocks[0], new(spec.Key, spec.Tab, spec.Label, mixed ? null : first,
            spec.Options == null ? spec.Input : "choice", spec.Choices, null, null, null) { Mixed = mixed }, null) { ParagraphBlocks = blocks };
    }

    internal static Entry? Describe(ReportDefinitionPart part, PropertySpec spec, Block block, bool canCreate, string tab, string? fallback = null)
    {
        var cell = block.Cells.ElementAtOrDefault(spec.Field);
        string? value = cell?.Value ?? fallback;
        if (spec.Input is "boolean" or "inverse" && cell != null)
            value = (spec.Input == "inverse" ? value == "0" : value != "0") ? "true" : "false";
        bool hasSlot = (uint)spec.Slot < (uint)block.Slots.Count;
        var slot = hasSlot ? block.Slots[spec.Slot] : default;
        NativeFormula? stored = hasSlot && slot.Ordinal >= 0 && slot.Pool == 1 ? part.Formulas.ElementAtOrDefault(slot.Ordinal) : null;
        if (stored != null && (stored.Purpose != 6 || !stored.Name.Equals(slot.Name, StringComparison.OrdinalIgnoreCase))) stored = null;
        bool canFormula = hasSlot && (stored != null || canCreate && slot.Name.Length == 0 && slot.Ordinal == -1);
        if (value == null && !canFormula) return null;
        return new(spec, block, new(spec.Key, tab, spec.Label, value,
            spec.Options != null ? "choice" : spec.Input == "inverse" ? "boolean" : spec.Input, spec.Choices,
            canFormula ? spec.Result : null, stored?.Text, stored?.Syntax)
            { DefaultValuesForNulls = canFormula ? stored == null ? false : stored.DefaultValuesForNulls : null }, stored);
    }

    private static string FieldTab(byte? type) => type switch
    {
        <= 7 => "Number",
        8 => "Boolean",
        9 => "Date",
        10 => "Time",
        15 => "Date and time",
        _ => "Paragraph"
    };

    internal Entry Get(string key) => Entries.FirstOrDefault(e => e.Spec.Key == key) ??
        throw new ArgumentException("This property is unavailable on the selected object.");

    internal static string? FontValue(ReportFont font, string key) => key switch
    {
        "FontName" => font.Family,
        "FontSize" => font.Size.ToString(CultureInfo.InvariantCulture),
        "FontStyle" => ((font.Bold ? 1 : 0) + (font.Italic ? 2 : 0)).ToString(CultureInfo.InvariantCulture),
        "Underline" => font.Underline ? "true" : "false",
        "Strikeout" => font.Strikeout ? "true" : "false",
        _ => null
    };

    internal static ReportFont ChangeFont(ReportFont font, string key, string value) => key switch
    {
        "FontName" => font with { Family = value },
        "FontSize" when double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var size) => font with { Size = size },
        "FontStyle" => font with { Bold = value is "1" or "3", Italic = value is "2" or "3" },
        "Underline" => font with { Underline = value == "true" },
        "Strikeout" => font with { Strikeout = value == "true" },
        _ => throw new ArgumentException("Enter a valid font setting.")
    };
}

public sealed partial class ReportDocument
{
    public byte[] SetObjectFormat(ObjectFormatChange change)
    {
        if (change.Target.TextElement.HasValue)
        {
            var (part, _) = WritableScope(change.Target.Scope);
            var selected = SelectedTextElement(part, change.Target);
            if (change.OtherSections != null || change.Properties.Count > 6 || change.Properties.Select(p => p.Key).Distinct().Count() != change.Properties.Count)
                throw new ArgumentException("Specify each font property once.");
            var available = selected.Entries(part).ToDictionary(e => e.Spec.Key);
            var result = this;
            foreach (var edit in change.Properties)
            {
                if (!available.TryGetValue(edit.Key, out var entry) || edit.ChangesFormula && entry.Property.ResultType == null)
                    throw new ArgumentException("This property is unavailable on the selected text element.");
                if (edit.Value != null) result = result.ChangeFormat(change.Target, edit, formula: false);
                if (edit.ChangesFormula) result = result.ChangeFormat(change.Target, edit, formula: true);
            }
            return result.original;
        }
        if (change.Target.CrossTabExpert)
            return SetCrossTabProperties(change);
        if (change.Target.ChartExpert)
        {
            var sheet = InspectFormat(change.Target);
            // SetChartData checks the type and data settings against the sheet itself.
            if (change.OtherSections != null || change.Properties.Any(e => e.ChangesFormula || !NativeChart.DataKeys.Contains(e.Key) &&
                !sheet.Properties.Any(p => p.Key == e.Key && p.Input is "text" or "choice")))
                throw new ArgumentException("Choose a writable chart setting.");
            if (change.Properties.Any(e => NativeChart.DataKeys.Contains(e.Key))) return SetChartData(change, sheet);
        }
        if (change.Target is { Index: -1, Section: not null, Placement: null, Declaration: null, Group: null })
            return SetSectionProperties(change);
        if (change.OtherSections != null) throw new ArgumentException("Select a section to edit section properties.");
        if (change.Target.Group != null) return SetGroupProperties(change);
        if (change.Target is { Index: -1, Section: int section, Placement: int placement, Declaration: null })
        {
            var (part, layout) = WritableScope(change.Target.Scope);
            if ((uint)section < layout.Sections.Count && (uint)placement < layout.Sections[section].Objects.Count &&
                layout.Sections[section].Objects[placement] is { FormatIndex: null, CanRename: true } obj &&
                part.OlapGrids.Find(g => g.Id(part.Scope) == obj.Id) is { ObjectName: { } name } grid &&
                change.Properties is [{ Key: "ObjectName", Value: { } value, ChangesFormula: false }])
            {
                if (value == obj.Name) return original;
                ValidateControlName(layout, value, obj);
                return WriteContents(part, name.Rename(part, grid.Start, value, false));
            }
            throw new ArgumentException("This property is available for inspection only.");
        }
        if (change.Target.Index < 0 || change.Target.Section != null || change.Target.Placement != null || change.Target.Declaration != null)
            throw new ArgumentException("This item is available for inspection only.");
        if (change.Properties.Count > FormatProperties.Specs.Length + ObjectPropertySheet.EditableKeys.Count + CaptionSettings.Length || change.Properties.Select(p => p.Key).Distinct().Count() != change.Properties.Count)
            throw new ArgumentException("Specify each format property once.");
        // Build the transaction entirely in memory. New declarations can shift the following records;
        // resolve the selected placement by its stable ordinal after each structural change.
        var objectEdits = change.Properties.Where(p => ObjectPropertySheet.EditableKeys.Contains(p.Key)).ToArray();
        var current = objectEdits.Length == 0 ? this : ApplyPlacementProperties(change.Target, objectEdits, change.AllowDiagonalLines);
        if ((change.Properties.FirstOrDefault(p => p.Key == "DecimalPlaces")?.Value != null ||
             change.Properties.FirstOrDefault(p => p.Key == "Rounding")?.Value != null) &&
            !change.Properties.Any(p => p.Key == "SystemDefaults" && p.Value != null))
        {
            var (part, _) = current.WritableScope(change.Target.Scope);
            var sheet = new ObjectFormatting(part, change.Target.Index);
            // Crystal changes the selected number style to Custom when its decimal or rounding setting changes.
            bool changedLiteral =
                change.Properties.FirstOrDefault(p => p.Key == "DecimalPlaces")?.Value is { } decimals && sheet.Get("DecimalPlaces").Property.Value != decimals ||
                change.Properties.FirstOrDefault(p => p.Key == "Rounding")?.Value is { } rounding && sheet.Get("Rounding").Property.Value != rounding;
            if (changedLiteral && sheet.Entries.Any(e => e.Property is { Key: "SystemDefaults", Value: "true" }))
                current = current.ChangeFormat(change.Target, new("SystemDefaults", "false"), formula: false);
        }
        // A box stored with mixed edges offers each edge for the whole change, whatever their order.
        bool edges = WritableScope(change.Target.Scope).Part.Controls.ElementAtOrDefault(change.Target.Index) is { Kind: "Box", Drawing: null };
        foreach (var edit in current.HyperlinkEdits(change).Where(p => !ObjectPropertySheet.EditableKeys.Contains(p.Key)))
        {
            if (Array.Find(CaptionSettings, s => s.Key == edit.Key) is { } setting)
            {
                current = current.ChangeSubreportCaption(change.Target, edit, setting);
                continue;
            }
            if (edit.Value != null) current = current.ChangeFormat(change.Target, edit, formula: false, edges);
            if (edit.ChangesFormula) current = current.ChangeFormat(change.Target, edit, formula: true, edges);
        }
        return current.original;
    }

    private IReadOnlyList<PropertyEdit> HyperlinkEdits(ObjectFormatChange change)
    {
        var type = change.Properties.FirstOrDefault(p => p.Key == "HyperlinkType")?.Value;
        var link = change.Properties.FirstOrDefault(p => p.Key == "Hyperlink");
        if (type == null && link?.Value == null) return change.Properties;
        var (part, _) = WritableScope(change.Target.Scope);
        var sheet = new ObjectFormatting(part, change.Target.Index);
        PropertyEdit? replacement = null;
        if (type == "6")
        {
            var entry = sheet.Get("Hyperlink");
            replacement = new("Hyperlink", Value:entry.Property.Value == null ? null : "", Formula:entry.Stored == null ? null : "");
        }
        else if (type is "4" or "5" && sheet.Control.Reference is { Length: > 0 } field)
        {
            // SP40 saves a normal Crystal formula that refers to the selected database or formula field.
            var reference = "{" + field + "}";
            replacement = new("Hyperlink", Value:"", Formula:type == "5" ? "\"mailto:\" & " + reference : reference, Syntax:"Crystal");
        }
        else if (link?.Value is { Length: > 0 } value && (type ?? sheet.Get("HyperlinkType").Property.Value) == "1" &&
            !value.Contains(':') && value.Contains('@'))
            replacement = link with { Value = "mailto:" + value };
        return replacement == null ? change.Properties : [..change.Properties.Where(p => p.Key != "Hyperlink"), replacement];
    }

    private ReportDocument ChangeFormat(FormatTarget target, PropertyEdit edit, bool formula, bool edges = false)
    {
        var (part, layout) = WritableScope(target.Scope);
        ObjectFormatting.Entry Resolve() => target.TextElement.HasValue
            ? SelectedTextElement(part, target).Entries(part).Single(e => e.Spec.Key == edit.Key)
            : target.Section is int index
            ? SectionFormatting.Entries(part, layout.Sections[index]).FirstOrDefault(e => e.Spec.Key == edit.Key)
                ?? throw new ArgumentException("This property is unavailable on the selected section.")
            : new ObjectFormatting(part, target.Index, edges).Get(edit.Key);
        var entry = Resolve();
        var spec = entry.Spec;
        if (entry.Block is not { } block)
        {
            if (formula || !int.TryParse(edit.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int limit))
                throw new ArgumentException("Enter a whole number from 0 to 2,147,483,647 for the line limit.");
            var control = part.Controls[target.Index];
            if (limit == control.TextMaxLines) return this;
            var bytes = (byte[])part.Payload.Clone();
            control.SetTextMaxLines(bytes, limit);
            return Open(WriteContents(part, ContentsCodec.Encode(bytes, part.Envelope)));
        }
        byte[] ReplaceBlock(byte[] replacement)
        {
            byte[] payload = [..part.Payload.AsSpan(0, block.Offset), ..replacement,
                ..part.Payload.AsSpan(block.Offset + block.StoredLength)];
            return WriteContents(part, ContentsCodec.Encode(payload, part.Envelope));
        }
        if (!formula)
        {
            var value = edit.Value!;
            if (entry.Property.Value == null && !entry.Property.Mixed) throw new ArgumentException("This property requires a formula.");
            if (entry.Property.Value == value) return this;
            if (entry.Property.Choices != null && !entry.Property.Choices.Any(c => c.Value == value) ||
                entry.Property.Input == "boolean" && value is not ("true" or "false") ||
                entry.Property.Input == "color" && value.Length == 0) throw new ArgumentException("Choose a valid " + spec.Label.ToLowerInvariant() + ".");
            if (entry.ParagraphBlocks is { } paragraphs)
                return Open(WriteCaptionFormat(part, part.Controls[target.Index], spec, paragraphs, value));
            if (spec.Tag == 257 && spec.Field < 0)
            {
                if (entry.ElementFont is { } face)
                {
                    var changed = ObjectFormatting.ChangeFont(face.Format, spec.Key, value);
                    changed.Validate();
                    using var output = new MemoryStream();
                    var bytes = (byte[])part.Payload.Clone();
                    output.Write(bytes, 0, face.Face.Offset);
                    face.Write(output, bytes, changed);
                    output.Write(bytes, face.Face.End, bytes.Length - face.Face.End);
                    return Open(WriteContents(part, ContentsCodec.Encode(output.ToArray(), part.Envelope)));
                }
                var control = part.Controls[target.Index];
                var font = ObjectFormatting.ChangeFont(control.UniformFont!, spec.Key, value);
                return Open(SaveDesign(new DesignChanges { Fonts = { [control.Id] = font } }));
            }
            if (spec.Input is "boolean" or "inverse") value = (value == "true") != (spec.Input == "inverse") ? "1" : "0";
            return Open(ReplaceBlock(block.SetValue(block.Cells[spec.Field], value)));
        }
        if (entry.Property.ResultType == null) throw new ArgumentException("This property has no writable conditional formula.");
        var old = entry.Stored;
        var uses = NativeConditions.CountUses(part.Records);
        string source = edit.Formula ?? old?.Text ?? throw new ArgumentException("Enter a conditional formula before changing its null treatment.");
        if (string.IsNullOrWhiteSpace(source))
        {
            if (old == null) return this;
            // Other references keep their ordinal. A cleared private slot can be reused on the next edit.
            var detached = Open(ReplaceBlock(block.SetHook(spec.Slot, "", -1)));
            if (uses.GetValueOrDefault(old.Ordinal) != 1) return detached;
            return detached.EmptyFormattingFormula(target.Scope, old.Ordinal);
        }
        string syntax = edit.Syntax ?? entry.Property.Syntax ?? "Crystal";
        if (old != null && edit.Matches(old, source, syntax)) return this;
        string name = old?.Name ?? spec.Hook!;
        var write = old != null && uses.GetValueOrDefault(old.Ordinal) == 1 ? old :
            part.Formulas.OfType<NativeFormula>().FirstOrDefault(f => f.Purpose == 6 && f.Name == name && f.Text.Length == 0 && f.DefaultValuesForNulls.HasValue && !uses.ContainsKey(f.Ordinal));
        var script = new ScriptChange(target.Scope, name, syntax, entry.Property.ResultType, source)
            { Ordinal = write?.Ordinal, Kind = "Formatting", DefaultValuesForNulls = edit.NullModeFor(old, write) };
        int ordinal = write?.Ordinal ?? ReportScripts.Pool(part)!.Count;
        if (ordinal > short.MaxValue) throw new ArgumentException("The conditional formula pool is full.");
        var updated = Open(WriteContents(part, ReportScripts.Write(part, script, formatProperty: true, sourceTemplate: old)));
        if (old != null && old.Ordinal == ordinal) return updated;
        (part, layout) = updated.WritableScope(target.Scope);
        entry = Resolve();
        block = entry.Block ?? throw new InvalidDataException("The selected format block changed during the edit.");
        return Open(ReplaceBlock(block.SetHook(spec.Slot, name, ordinal)));
    }

    private byte[] WriteCaptionFormat(ReportDefinitionPart part, ControlRecord control, PropertySpec spec, Block[] blocks, string value)
    {
        bool face = spec.Tag == 257 && spec.Field < 0;
        var bytes = face ? (byte[])part.Payload.Clone() : part.Payload;
        using var output = new MemoryStream();
        int cursor = 0;
        for (int i = 0; i < blocks.Length; i++)
        {
            if (face)
            {
                var record = control.Fonts[i];
                var font = ObjectFormatting.ChangeFont(record.Format, spec.Key, value);
                if (font == record.Format) continue;
                font.Validate();
                output.Write(bytes, cursor, record.Face.Offset - cursor);
                record.Write(output, bytes, font);
                cursor = record.Face.End;
            }
            else
            {
                var block = blocks[i];
                var cell = block.Cells[spec.Field];
                if (cell.Value == value) continue;
                output.Write(bytes, cursor, block.Offset - cursor);
                output.Write(block.SetValue(cell, value));
                cursor = block.Offset + block.StoredLength;
            }
        }
        output.Write(bytes, cursor, bytes.Length - cursor);
        if (output.Length > ContentsCodec.MaxPayloadSize) throw new InvalidDataException("The edited report exceeds the supported layout size.");
        return WriteContents(part, ContentsCodec.Encode(output.ToArray(), part.Envelope));
    }
}
