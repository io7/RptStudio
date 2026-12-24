using System.Globalization;
using System.Text;
using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

/// <summary>
/// The PromptManager stream of one report design: up to four XML documents ("slots"), each compressed and encrypted on
/// its own like Contents, with a zero IV. The 32-byte tag-365 record in Contents holds (Int32 offset, Int32 length) per slot.
/// Slot 0 holds a Parameter MetaObject per parameter, slot 1 its PromptGroup with the pick list, slot 3 the same PromptGroup
/// without the pick list (SP40 reads the prompt options there). Slot 2 has not been seen and is kept as stored.
/// An edit replaces the text of the elements whose value changes; other parameters and unknown elements keep their bytes.
/// Layout: evidence/R-004/tag122-layout.md, section 3.
/// </summary>
internal sealed class NativePromptManager
{
    internal const int TableTag = 365;
    private const int SlotCount = 4, ParameterSlot = 0, GroupSlot = 1, PromptSlot = 3;
    internal const string RootStart = "<CRMetaObjects xmlns=\"http://www.crystaldecisions.com/report\" " +
        "xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\" " +
        "xsi:type=\"CRMetaObjects\" version=\"2\">";
    private const string RootEnd = "</CRMetaObjects>";
    private static readonly UTF8Encoding Strict = new(false, true);
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    private readonly PromptDocument?[] documents = new PromptDocument?[SlotCount];
    private readonly byte[]? original;

    /// <summary>The tag-365 record.</summary>
    internal TslvRecord Table { get; }

    private NativePromptManager(TslvRecord table, byte[]? stream) => (Table, original) = (table, stream);

    internal static NativePromptManager? Read(byte[] payload, List<TslvRecord> records, byte[]? stream, out string? problem)
    {
        problem = null;
        var tables = records.Where(r => r.Tag == TableTag).Take(2).ToArray();
        if (tables.Length != 1 || tables[0] is not { Schema: 0x700, Data.Length: 32 } table || payload[table.StreamOffset] != 0xf9)
        {
            problem = "This report has no prompt table that RptStudio can update.";
            return null;
        }
        var manager = new NativePromptManager(table, stream);
        int budget = ContentsCodec.MaxPayloadSize;
        for (int slot = 0; slot < SlotCount; slot++)
        {
            int offset = table.ReadInt32BE(slot * 8), length = table.ReadInt32BE(slot * 8 + 4);
            if (length == 0) continue;
            if (stream == null || offset < 0 || length < 0 || offset > stream.Length - length)
            {
                problem = "The prompt table does not match the PromptManager stream.";
                return null;
            }
            var segment = stream.AsSpan(offset, length).ToArray();
            try
            {
                string text = Strict.GetString(ContentsCodec.DecodeSegment(segment, ref budget));
                if (XmlSpans.Parse(text) is not { Root.Name: "CRMetaObjects" } document) throw new InvalidDataException();
                manager.documents[slot] = new PromptDocument(document, segment);
            }
            catch (Exception e) when (e is InvalidDataException or DecoderFallbackException or IOException)
            {
                problem = "RptStudio cannot read the PromptManager stream of this report.";
                return null;
            }
        }
        return manager;
    }

    // ---- Reading ------------------------------------------------------------------------------------------------

    /// <summary>The PromptManager side of one parameter, found by the crobj ID that its tag-122 record stores.</summary>
    internal sealed record Entry(string Id, string GroupId)
    {
        public string? Problem { get; init; }
        public string ShowOnPanel { get; init; } = "None";
        public IReadOnlyList<string> DefaultTexts { get; init; } = [];
        public bool DefaultsAreSimple { get; init; }
        internal Dictionary<string, string?> Prompt { get; init; } = [];
        internal List<(string Value, string Description)>? Rows { get; init; }
        internal string? ParameterType { get; init; }

        /// <summary>The single discrete default value in canonical text, or null.</summary>
        internal string? DefaultValue(string type) =>
            DefaultsAreSimple && DefaultTexts.Count == 1 ? ParseDefault(type, DefaultTexts[0]) : null;
    }

    private static readonly string[] PromptFields = ["Name", "Desc", "ValueType", "Nullable", "AllowMultiValues", "AllowDiscreteValue",
        "AllowRangeValue", "AllowCustomValue", "HasRangeLimit", "Min", "Max", "EditMask", "IsPassword", "ValueRequired"];

    // A slot owns its original bytes, current text and lookups. Keep the tree we validated on
    // open. Replacing the text invalidates both the node offsets and the index into that tree.
    private sealed class PromptDocument(XmlSpans? loaded = null, byte[]? segment = null)
    {
        private readonly string? stored = loaded?.Text;
        private XmlSpans? parsed = loaded;
        private ILookup<string?, XmlSpans.Node>? ids;

        internal string Text { get; private set; } = loaded?.Text ?? RootStart + RootEnd;
        internal bool Changed => Text != stored;
        internal XmlSpans Xml => parsed ??= XmlSpans.Parse(Text) ?? throw new InvalidDataException("The PromptManager XML is not well formed.");

        internal IEnumerable<XmlSpans.Node> Find(string id)
        {
            var doc = Xml;
            // A missing ID must stay distinct from every stored or requested string.
            ids ??= doc.Root.All("MetaObject").ToLookup(m => doc.Value(m.Child("ID")));
            return ids[id];
        }

        internal void Replace(string text)
        {
            Text = XmlSpans.Renumber(text);
            parsed = null;
            ids = null;
        }

        internal byte[] Encode() => !Changed && segment != null ? segment : ContentsCodec.EncodeSegment(Strict.GetBytes(Text));
    }

    internal Entry? Find(string id)
    {
        if (documents[ParameterSlot] is not { } slot) return null;
        var parameters = slot.Xml;
        var metas = slot.Find(id).ToArray();
        if (metas.Length != 1) return metas.Length == 0 ? null : new Entry(id, "") { Problem = "The parameter has more than one prompt definition." };
        var meta = metas[0];
        var parameter = meta.Child("Object");
        string group = parameters.Value(parameter?.Child("PromptGroupRef")) ?? "";
        var entry = new Entry(id, group);
        if (parameter == null || parameters.Attribute(parameter, "xsi:type") != "Parameter" || group.Length == 0)
            return entry with { Problem = "The parameter has no prompt group that RptStudio can edit." };
        string? panel = null;
        foreach (var property in meta.Child("Properties")?.All("Property") ?? [])
            if (parameters.Value(property.Child("Name")) == "Int_ShowOnViewerPanel") panel = parameters.Value(property.Child("Value"));
        var defaults = parameter.Child("DefaultValues");
        var values = defaults?.Children ?? [];
        bool simple = defaults != null && values.All(v => v.Name == "Value" && parameters.Attribute(v, "xsi:type") == "DiscreteValue" &&
            parameters.Value(v.Child("IsNull")) == "false" && parameters.Value(v.Child("Description")) == "" &&
            parameters.Value(v.Child("Value")) is { Length: > 0 });
        var texts = values.Select(v => parameters.Value(v.Child("Value")) ?? "").ToArray();
        entry = entry with
        {
            ShowOnPanel = panel switch { "0" => "None", "1" => "Editable", "2" => "ReadOnly", _ => "" },
            DefaultTexts = texts, DefaultsAreSimple = simple && texts.Length <= 1, ParameterType = parameters.Value(parameter.Child("ValueType"))
        };
        if (entry.ShowOnPanel.Length == 0) return entry with { Problem = "The parameter has a viewer panel setting that RptStudio does not edit." };
        if (documents[2]?.Text is { } other && (other.Contains(id, StringComparison.Ordinal) || other.Contains(group, StringComparison.Ordinal)))
            return entry with { Problem = "The parameter uses prompt settings that RptStudio does not edit." };
        var withList = Prompt(GroupSlot, group, true);
        var withoutList = Prompt(PromptSlot, group, false);
        if (withList == null || withoutList == null)
            return entry with { Problem = "The parameter's prompt is not a single prompt with a static list of values." };
        foreach (string field in PromptFields)
            if (withList.Value.Fields[field] != withoutList.Value.Fields[field])
                return entry with { Problem = "The parameter's two prompt copies differ. Open and save the report in SAP Crystal Reports first." };
        return entry with { Prompt = withoutList.Value.Fields, Rows = withList.Value.Rows };
    }

    private (Dictionary<string, string?> Fields, List<(string, string)> Rows)? Prompt(int slot, string group, bool withList)
    {
        if (documents[slot] is not { } document) return null;
        var doc = document.Xml;
        var metas = document.Find(group).ToArray();
        if (metas.Length != 1 || metas[0].Child("Object") is not { } promptGroup || doc.Attribute(promptGroup, "xsi:type") != "PromptGroup" ||
            promptGroup.Child("Prompts")?.Children is not [{ Name: "Prompt" } prompt]) return null;
        var fields = new Dictionary<string, string?>();
        foreach (string field in PromptFields)
        {
            if (prompt.All(field).Count() != 1) return null;
            fields[field] = doc.Value(prompt.Child(field));
        }
        var list = prompt.Child("PickList");
        if (!withList) return list == null ? (fields, []) : null;
        if (list?.Child("Columns") is not { } columns || list.Child("Rows") is not { } rows || columns.Children.Count != 2 ||
            doc.Value(columns.Children[0].Child("Name")) != "Value" || doc.Value(columns.Children[1].Child("Name")) != "Description" ||
            doc.Value(columns.Children[0].Child("ValueType")) != fields["ValueType"]) return null;
        var result = new List<(string, string)>();
        foreach (var row in rows.Children)
        {
            if (row.Name != "Row" || row.Child("Values")?.Children is not [{ Name: "Value" } value, { Name: "Value" } description] ||
                doc.Value(value) is not { } text || doc.Value(description) is not { } meaning) return null;
            result.Add((text, meaning));
        }
        return (fields, result);
    }

    // ---- Text forms ---------------------------------------------------------------------------------------------

    /// <summary>A pick-list value or bound as SP40 writes it: <c>Date(2024,01,15)</c>, <c>Time(08,30,00)</c>, plain numbers.</summary>
    internal static string ValueText(string type, string value) => type switch
    {
        "Date" => DateOnly.ParseExact(value, "yyyy-MM-dd", Invariant).ToString("'Date('yyyy','MM','dd')'", Invariant),
        "Time" => TimeOnly.ParseExact(value, "HH:mm:ss", Invariant).ToString("'Time('HH','mm','ss')'", Invariant),
        "DateTime" => DateTime.ParseExact(value, "yyyy-MM-ddTHH:mm:ss", Invariant).ToString("'DateTime('yyyy','MM','dd','HH','mm','ss')'", Invariant),
        _ => value
    };

    /// <summary>A default value as SP40 writes it in slot 0.</summary>
    internal static string DefaultText(string type, string value) => type switch
    {
        "Boolean" => value == "true" ? "-1" : "0",
        "Date" => DateOnly.ParseExact(value, "yyyy-MM-dd", Invariant).ToString("M/d/yyyy", Invariant),
        // SP40 stores a time default with this fixed date (probe g/t_time).
        "Time" => value == "00:00:00" ? "11/30/1999" : "11/30/1999 " + TimeOnly.ParseExact(value, "HH:mm:ss", Invariant).ToString("h:mm:ss tt", Invariant),
        "DateTime" => DateTime.ParseExact(value, "yyyy-MM-ddTHH:mm:ss", Invariant)
            .ToString(value.EndsWith("T00:00:00", StringComparison.Ordinal) ? "M/d/yyyy" : "M/d/yyyy h:mm:ss tt", Invariant),
        _ => value
    };

    internal static string? ParseDefault(string type, string text)
    {
        string[] formats = ["M/d/yyyy h:mm:ss tt", "M/d/yyyy", "h:mm:ss tt", "M/d/yyyy H:mm:ss"];
        switch (type)
        {
            case "Boolean": return text is "-1" or "1" or "true" or "True" ? "true" : text is "0" or "false" or "False" ? "false" : null;
            case "Number" or "Currency":
                return double.TryParse(text, NumberStyles.Float, Invariant, out double n) && double.IsFinite(n) ? n.ToString("R", Invariant) : null;
            case "Date" or "Time" or "DateTime":
                if (!DateTime.TryParseExact(text, formats, Invariant, DateTimeStyles.None, out var moment)) return null;
                return moment.ToString(type switch { "Date" => "yyyy-MM-dd", "Time" => "HH:mm:ss", _ => "yyyy-MM-ddTHH:mm:ss" }, Invariant);
            default: return text;
        }
    }

    /// <summary>The prompt elements of a definition, as SP40 writes them in slots 1 and 3.</summary>
    internal static Dictionary<string, string> PromptValues(ParameterDefinition d, string nullable = "false")
    {
        bool limited = d.MinLength.HasValue || d.MinValue != null;
        string min, max;
        if (d.Type == "String")
            (min, max) = limited ? (d.MinLength!.Value.ToString(Invariant), d.MaxLength!.Value.ToString(Invariant)) : ("0", "0");
        else if (limited) (min, max) = (ValueText(d.Type, d.MinValue!), ValueText(d.Type, d.MaxValue!));
        else (min, max) = d.Type switch
        {
            "Boolean" => ("false", "false"),
            "Date" => ("Date(1899,12,30)", "Date(1899,12,30)"),
            "Time" => ("Time(00,00,00)", "Time(00,00,00)"),
            "DateTime" => ("DateTime(1899,12,30,00,00,00)", "DateTime(1899,12,30,00,00,00)"),
            _ => ("0", "0")
        };
        return new()
        {
            ["Name"] = d.Name + " Prompt",
            ["Desc"] = d.PromptText,
            ["ValueType"] = d.Type,
            ["Nullable"] = nullable,
            ["AllowMultiValues"] = Flag(d.AllowMultipleValues),
            ["AllowDiscreteValue"] = Flag(d.ValueKind != "Range"),
            ["AllowRangeValue"] = Flag(d.ValueKind != "Discrete"),
            ["AllowCustomValue"] = Flag(d.AllowCustomValues),
            ["HasRangeLimit"] = Flag(limited),
            ["Min"] = min,
            ["Max"] = max,
            ["EditMask"] = d.EditMask,
            ["IsPassword"] = "false",
            ["ValueRequired"] = Flag(!d.Optional)
        };
        static string Flag(bool value) => value ? "true" : "false";
    }

    private static string PanelValue(string panel) => panel switch { "Editable" => "1", "ReadOnly" => "2", _ => "0" };

    private static string Rows(ParameterDefinition d) => string.Concat(d.Values.Select(v =>
        "<Row xsi:type=\"PromptPickListRow\" id=\"0\"><Values>" + XmlSpans.Element("Value", ValueText(d.Type, v.Value)) +
        XmlSpans.Element("Value", v.Description ?? "") + "</Values></Row>"));

    private static string Defaults(ParameterDefinition d) => d.DefaultValue == null ? "" :
        "<Value xsi:type=\"DiscreteValue\" id=\"0\"><IsNull>false</IsNull><Description/>" +
        XmlSpans.Element("Value", DefaultText(d.Type, d.DefaultValue)) + "</Value>";

    // A link parameter has no default values element, a hidden group and no limits.
    private static string ParameterMeta(ParameterDefinition d, string id, string group, bool link = false) =>
        "<MetaObject xsi:type=\"CRMetaObject\" id=\"0\">" + XmlSpans.Element("ID", id) + XmlSpans.Element("Desc", d.Name) +
        "<Type>Parameter</Type><Properties>" +
        "<Property><Name>Boolean_MutuallyExclusiveGroup</Name><Value VariantType=\"Boolean\">-1</Value></Property>" +
        "<Property><Name>Boolean_PartOfGroup</Name><Value VariantType=\"Boolean\">0</Value></Property>" +
        "<Property><Name>Int_ShowOnViewerPanel</Name><Value VariantType=\"Integer\">" + PanelValue(d.ShowOnPanel) + "</Value></Property>" +
        "<Property><Name>Int_ShowValueOrDescription</Name><Value VariantType=\"Integer\">0</Value></Property></Properties>" +
        "<Object xsi:type=\"Parameter\" id=\"0\">" + XmlSpans.Element("Name", d.Name) + XmlSpans.Element("ValueType", d.Type) +
        XmlSpans.Element("PromptGroupRef", group) +
        (link ? "" : "<DefaultValues xsi:type=\"Values\" id=\"0\">" + Defaults(d) + "</DefaultValues>") +
        "</Object></MetaObject>";

    private static string GroupMeta(ParameterDefinition d, string group, bool withList, bool link = false)
    {
        var values = PromptValues(d, link && NativeParameterRecord.LinkIsNullable(d.Type) ? "true" : "false");
        var prompt = new StringBuilder("<Prompt xsi:type=\"Prompt\" id=\"0\">");
        foreach (string field in PromptFields)
        {
            if (link && field is "Min" or "Max") continue;
            if (field == "IsPassword" && withList)
                prompt.Append("<PickList xsi:type=\"PromptPickList\" id=\"0\"><SortingIndex>0</SortingIndex><SortingType>NoSort</SortingType>" +
                    "<Columns><Column xsi:type=\"PromptPickListColumn\" id=\"0\"><Name>Value</Name>" + XmlSpans.Element("ValueType", d.Type) +
                    "<Visible>true</Visible></Column><Column xsi:type=\"PromptPickListColumn\" id=\"0\"><Name>Description</Name>" +
                    "<ValueType>String</ValueType><Visible>true</Visible></Column></Columns><Rows>" + Rows(d) + "</Rows></PickList>");
            prompt.Append(XmlSpans.Element(field, values[field]));
            if (field == "Name") prompt.Append("<FieldID/>");
        }
        prompt.Append("</Prompt>");
        string name = d.Name + " Prompt Group";
        return "<MetaObject xsi:type=\"CRMetaObject\" id=\"0\">" + XmlSpans.Element("ID", group) + XmlSpans.Element("Desc", name) +
            "<Type>PromptGroup</Type><Properties><Property><Name>Hidden</Name><Value VariantType=\"Boolean\">" + (link ? "-1" : "0") +
            "</Value></Property></Properties>" +
            "<Object xsi:type=\"PromptGroup\" id=\"0\">" + XmlSpans.Element("Name", name) + "<Prompts xsi:type=\"Prompts\" id=\"0\">" +
            prompt + "</Prompts></Object></MetaObject>";
    }

    // ---- Editing ------------------------------------------------------------------------------------------------

    private void Append(int slot, string meta)
    {
        var document = documents[slot] ??= new PromptDocument();
        int at = document.Xml.Root.CloseStart;
        document.Replace(document.Text[..at] + meta + document.Text[at..]);
    }

    internal void Add(ParameterDefinition d, string id, string group, bool link = false)
    {
        Append(ParameterSlot, ParameterMeta(d, id, group, link));
        Append(GroupSlot, GroupMeta(d, group, true, link));
        Append(PromptSlot, GroupMeta(d, group, false, link));
    }

    internal void Remove(string id, string group)
    {
        Drop(ParameterSlot, id);
        Drop(GroupSlot, group);
        Drop(PromptSlot, group);
    }

    private void Drop(int slot, string id)
    {
        if (documents[slot] is not { } document) return;
        var edits = document.Find(id).Select(m => (m.Start, m.End, "")).ToArray();
        if (edits.Length != 1) throw new InvalidDataException("The parameter's prompt definition could not be found.");
        document.Replace(XmlSpans.Splice(document.Text, edits));
    }

    /// <summary>Rewrite the elements whose value differs between two definitions of the parameter.</summary>
    internal void Update(Entry entry, ParameterDefinition before, ParameterDefinition after)
    {
        // Slot 0: the Parameter object.
        var document = documents[ParameterSlot]!;
        var doc = document.Xml;
        var meta = document.Find(entry.Id).Single();
        var parameter = meta.Child("Object")!;
        var edits = new List<(int, int, string)>();
        void Set(XmlSpans.Node? node, string? oldValue, string newValue)
        {
            if (oldValue == newValue) return;
            if (node == null) throw new InvalidDataException("The prompt definition lacks an element RptStudio needs to change.");
            edits.Add(node.Attributes.Count > 0 ? Content(doc, node, XmlSpans.Escape(newValue)) : (node.Start, node.End, XmlSpans.Element(node.Name, newValue)));
        }
        Set(meta.Child("Desc"), before.Name, after.Name);
        Set(parameter.Child("Name"), before.Name, after.Name);
        Set(parameter.Child("ValueType"), before.Type, after.Type);
        var panel = meta.Child("Properties")?.All("Property").FirstOrDefault(p => doc.Value(p.Child("Name")) == "Int_ShowOnViewerPanel");
        Set(panel?.Child("Value"), PanelValue(before.ShowOnPanel), PanelValue(after.ShowOnPanel));
        // A stored default that the dialog cannot show (several values, a range) stays until the default or the type changes.
        if (Defaults(before) != Defaults(after) || before.Type != after.Type)
            edits.Add(Content(doc, parameter.Child("DefaultValues") ?? throw new InvalidDataException("The prompt definition lacks its default values."), Defaults(after)));
        if (edits.Count > 0) document.Replace(XmlSpans.Splice(doc.Text, edits));

        // Slots 1 and 3: the PromptGroup and its prompt.
        var oldPrompt = PromptValues(before, entry.Prompt.GetValueOrDefault("Nullable") ?? "false");
        var newPrompt = PromptValues(after, entry.Prompt.GetValueOrDefault("Nullable") ?? "false");
        foreach (int slot in new[] { GroupSlot, PromptSlot })
        {
            document = documents[slot]!;
            doc = document.Xml;
            edits = [];
            var group = document.Find(entry.GroupId).Single();
            var promptGroup = group.Child("Object")!;
            Set(group.Child("Desc"), before.Name + " Prompt Group", after.Name + " Prompt Group");
            Set(promptGroup.Child("Name"), before.Name + " Prompt Group", after.Name + " Prompt Group");
            var prompt = promptGroup.Child("Prompts")!.Child("Prompt")!;
            foreach (string field in PromptFields) Set(prompt.Child(field), oldPrompt[field], newPrompt[field]);
            if (slot == GroupSlot)
            {
                var list = prompt.Child("PickList")!;
                Set(list.Child("Columns")!.Children[0].Child("ValueType"), before.Type, after.Type);
                if (Rows(before) != Rows(after)) edits.Add(Content(doc, list.Child("Rows")!, Rows(after)));
            }
            if (edits.Count > 0) document.Replace(XmlSpans.Splice(doc.Text, edits));
        }
    }

    /// <summary>Replace the content of an element and keep its start tag; a self-closing element gets an end tag.</summary>
    private static (int, int, string) Content(XmlSpans doc, XmlSpans.Node node, string content) => node.Empty
        ? (node.Start, node.End, doc.Text[node.Start..node.OpenEnd].TrimEnd('>').TrimEnd('/').TrimEnd() + ">" + content + "</" + node.Name + ">")
        : (node.OpenEnd, node.CloseStart, content);

    internal bool Changed => documents.Any(document => document?.Changed == true);

    /// <summary>
    /// The new PromptManager stream and tag-365 table. With no parameter left, SP40 removes the stream and zeroes the
    /// table (probe h), so the stream is null.
    /// </summary>
    internal byte[]? Write(out byte[] table)
    {
        table = new byte[32];
        bool empty = documents[2] == null && new[] { ParameterSlot, GroupSlot, PromptSlot }
            .All(slot => documents[slot]?.Xml.Root.Children.Any() != true);
        if (empty) return null;
        if (!Changed && original != null)
        {
            Table.Data.AsSpan(0, 32).CopyTo(table);
            return original;
        }
        using var stream = new MemoryStream();
        for (int slot = 0; slot < SlotCount; slot++)
        {
            if (documents[slot] is not { } document) continue;
            byte[] segment = document.Encode();
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(table.AsSpan(slot * 8), checked((int)stream.Length));
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(table.AsSpan(slot * 8 + 4), segment.Length);
            stream.Write(segment);
        }
        return stream.ToArray();
    }
}
