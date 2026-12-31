using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser.Chunks;
using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Core.Legacy85;

// Builds the Schema-7 field manager (tags 111..112), selection formulas (119),
// sorts (41), variables (278..279), and PromptManager / tag 365 from a decoded
// Crystal 8.5 model.
internal sealed class LegacyFieldManagerWriter
{
    internal sealed record FieldRef(string Name, byte Pool, int Slot, int LegacyId, LegacyField Field)
    {
        internal byte[] Encode() => [.. String(Name), Pool, .. UInt16(Slot)];
    }

    internal byte[] FieldManagerBlock { get; }
    internal byte[] RecordSelectionRecord { get; }
    internal byte[] GroupSelectionRecord { get; }
    internal byte[] SavedDataSelectionRecord { get; }
    internal byte[] SortRecords { get; }
    internal byte[] VariableBlock { get; }
    internal byte[] Table365 { get; }
    internal byte[]? PromptManagerStream { get; }
    internal IReadOnlyDictionary<int, FieldRef> FieldsByLegacyId { get; }
    internal int SortCount { get; }
    // Summaries left out of the copy, by legacy ID, with the caption the review names.
    internal IReadOnlyDictionary<int, string> OmittedSummaries { get; private init; } = new Dictionary<int, string>();

    // The grid's generated group names and order formulas, and its summary.
    internal sealed record GridFields(FieldRef RowName, FieldRef ColumnName, FieldRef RowOrder, FieldRef ColumnOrder, FieldRef Summary);
    internal GridFields? CrossTabFields { get; private init; }

    private LegacyFieldManagerWriter(
        byte[] fieldManagerBlock,
        byte[] recordSelectionRecord,
        byte[] groupSelectionRecord,
        byte[] savedDataSelectionRecord,
        byte[] sortRecords,
        byte[] variableBlock,
        byte[] table365,
        byte[]? promptManagerStream,
        Dictionary<int, FieldRef> fieldsByLegacyId,
        int sortCount)
    {
        FieldManagerBlock = fieldManagerBlock;
        RecordSelectionRecord = recordSelectionRecord;
        GroupSelectionRecord = groupSelectionRecord;
        SavedDataSelectionRecord = savedDataSelectionRecord;
        SortRecords = sortRecords;
        VariableBlock = variableBlock;
        Table365 = table365;
        PromptManagerStream = promptManagerStream;
        FieldsByLegacyId = fieldsByLegacyId;
        SortCount = sortCount;
    }

    internal static LegacyFieldManagerWriter Build(
        LegacyModel model,
        QuerySessionWriter qe,
        byte[] blankPayload,
        List<TslvRecord> blankRecords,
        ReadOnlySpan<byte> sourceSha256,
        LegacyConvertMode mode,
        List<LegacyConversionNotice> notices,
        List<LegacyConversionLoss> losses,
        LegacyCrossTabPlan? crossTab,
        IReadOnlySet<int> referencedIds)
    {
        var byId = new Dictionary<int, FieldRef>();
        var groupNameIds = model.Groups.Values.ToDictionary(g => g.NameField, g => g);

        // 1. Register Pool 0 (Database fields, tag 115), pruning unreferenced declarations as SP40 does.
        var dbEntries = new List<(int LegacyId, LegacyField Field, int QeFieldId, LegacyColumn Column)>();
        foreach (int id in model.FieldPools[0])
        {
            if (!referencedIds.Contains(id)) continue;
            var field = model.Fields[id];
            string source = field.Source ?? throw new InvalidDataException("Database field is missing its table.column source.");
            int dot = source.IndexOf('.');
            if (dot <= 0 || dot >= source.Length - 1)
                throw new InvalidDataException($"Invalid database field source '{source}'.");
            string alias = source[..dot];
            string columnName = source[(dot + 1)..];
            if (!qe.Fields.TryGetValue((alias, columnName), out var qeField))
                throw new InvalidDataException($"Database field '{source}' was not found in the query session.");
            int slot = dbEntries.Count;
            dbEntries.Add((id, field, qeField.FieldId, qeField.Column));
            byId[id] = new(source, 0, slot, id, field);
        }

        // 2. Register Pool 1 (Formulas, tag 119)
        var formulaEntries = new List<(int LegacyId, LegacyField Field)>();
        foreach (int id in model.FieldPools[1])
        {
            var field = model.Fields[id];
            int slot = formulaEntries.Count;
            formulaEntries.Add((id, field));
            byId[id] = new("@" + field.Name, 1, slot, id, field);
        }

        // 3. Register Pool 2 (Special fields, tag 120 — pool byte is 3!)
        // Preserve 8.5 pool order first, then append any remaining codes 0..17 in ascending order.
        // Duplicate special-field definitions alias the first slot for that code.
        var blankSpecials = ReadBlankSpecials(blankRecords);
        var specialCodes = new List<byte>(18);
        var slotByCode = new Dictionary<byte, int>();
        foreach (int id in model.FieldPools[2])
        {
            var field = model.Fields[id];
            byte code = checked((byte)field.Operation);
            if (!slotByCode.TryGetValue(code, out int slot))
            {
                slot = specialCodes.Count;
                slotByCode.Add(code, slot);
                specialCodes.Add(code);
            }
            byId[id] = new(SpecialFieldName(code), 3, slot, id, field);
        }
        for (byte code = 0; code < 18; code++)
        {
            if (slotByCode.TryAdd(code, specialCodes.Count)) specialCodes.Add(code);
        }

        // A converted grid has one generated order formula for its row field and
        // one for its column field, after the stored formulas.
        var gridOrders = new List<(NativeGroupField Field, FieldRef Order)>();
        var gridNames = new List<(NativeGroupField Field, FieldRef Name, byte Axis)>();
        if (crossTab != null)
        {
            foreach (var (axis, label, code) in new[] {
                (crossTab.Rows, "Row", LegacyCrossTabPlan.RowAxis), (crossTab.Columns, "Column", LegacyCrossTabPlan.ColumnAxis) })
            {
                var source = byId[axis.Field];
                var type = DatabaseStorageType(dbEntries[source.Slot].Column);
                var field = new NativeGroupField(source.Name, 0, source.Slot,
                    type.Type == 11 ? type.Width : 64, type.Type == 11 ? type.ByteLength : 128);
                string order = FormattableString.Invariant($"{label} #{LegacyCrossTabPlan.GroupLevel + 1} Order");
                gridOrders.Add((field, new("@" + order, 1, formulaEntries.Count + gridOrders.Count, 0, model.Fields[axis.Field])));
                gridNames.Add((field, new($"{label} #1 Name", 4, 0, axis.GroupName, model.Fields[axis.GroupName]), (byte)code));
            }
        }

        // 4. Register Pool 3 (Summaries, tag 127 — pool byte is 2!)
        // A cross-tab summary (References[1] != 0) is kept only with its converted grid.
        var summaryEntries = new List<(int LegacyId, LegacyField Field, int GroupLevel, int TargetId)>();
        var unread = new List<(int LegacyId, LegacyField Field, string Missing)>();
        foreach (int id in model.FieldPools[3])
        {
            var field = model.Fields[id];
            if (field.References is not { Length: 3 })
                throw new InvalidDataException("Summary field is missing its references.");
            int pairId = field.References[0];
            int gridId = field.References[1];
            int targetId = field.References[2];
            if (gridId != 0 && id != crossTab?.Summary) continue;
            // The grammar reads one field and no number for a summary. Writing the
            // calculation without its other input prints a value Crystal would not.
            if (gridId == 0 && UnreadInput(field.Operation) is { } missing)
            {
                unread.Add((id, field, missing));
                continue;
            }
            int groupLevel = gridId != 0 ? -1 : model.Groups.TryGetValue(pairId, out var group) ? group.Index + 1 : 0;
            int slot = summaryEntries.Count;
            summaryEntries.Add((id, field, groupLevel, targetId));
            // Reference name depends on target; defer until Pool 4 & 5 are registered too.
            byId[id] = new("", 2, slot, id, field);
        }

        // 5. Register Pool 4 (GroupName fields, tag 121 — pool byte is 4)
        // Order strictly by group.Index (0..N-1) so pool slot always matches group level.
        var groupNameEntries = new List<(int LegacyId, LegacyField Field, LegacyGroup Group)>();
        foreach (int id in model.FieldPools[4])
        {
            if (!groupNameIds.TryGetValue(id, out var group)) continue;
            groupNameEntries.Add((id, model.Fields[id], group));
        }
        groupNameEntries.Sort((a, b) => a.Group.Index.CompareTo(b.Group.Index));
        for (int slot = 0; slot < groupNameEntries.Count; slot++)
        {
            var (id, field, group) = groupNameEntries[slot];
            if (group.Index != slot)
                throw new InvalidDataException("Crystal 8.5 group name slots must match contiguous group indexes.");
            byId[id] = new(NativeGroupRecords.GroupName(group.Index), 4, slot, id, field);
        }
        // Grid group names follow the report group names, row first.
        for (int i = 0; i < gridNames.Count; i++)
        {
            var (field, name, axis) = gridNames[i];
            gridNames[i] = (field, name with { Slot = groupNameEntries.Count + i }, axis);
        }

        // 6. Register Pool 5 (Parameters, tag 122 — pool byte is 5)
        var paramEntries = new List<(int LegacyId, LegacyField Field)>();
        foreach (int id in model.FieldPools[5])
        {
            var field = model.Fields[id];
            int slot = paramEntries.Count;
            paramEntries.Add((id, field));
            byId[id] = new("?" + field.Name, 5, slot, id, field);
        }

        // Now resolve summary reference names (e.g. "Sum of Table.Col" or "Sum of @Formula").
        for (int i = 0; i < summaryEntries.Count; i++)
        {
            var entry = summaryEntries[i];
            if (!byId.TryGetValue(entry.TargetId, out var target))
                throw new InvalidDataException("Summary field references an unknown field.");
            // A grid cell uses the grid's own caption, which its measure editor reads.
            string name = entry.GroupLevel < 0
                ? CrossTabCalculation.Find(checked((byte)entry.Field.Operation))!.Caption(target.Name, 0)
                : SummaryPrefix(entry.Field.Operation) + target.Name;
            byId[entry.LegacyId] = new(name, 2, i, entry.LegacyId, entry.Field);
        }
        var omitted = new Dictionary<int, string>();
        foreach (var (id, field, missing) in unread)
        {
            string caption = SummaryPrefix(field.Operation) +
                (byId.TryGetValue(field.References![2], out var target) ? target.Name : "an unknown field");
            omitted.Add(id, caption);
            string msg = $"The converted report omits the summary '{caption}'. RptStudio cannot read its {missing} " +
                "from the Crystal 8.5 file, and a calculation without it would print a wrong value.";
            if (mode == LegacyConvertMode.Upgrade) losses.Add(new("Summary", msg));
            else notices.Add(new("Summary", msg));
        }
        // A formula keeps its text, which still names the calculation, but loses the stored link to it.
        void NameOmittedUses(LegacyField formula, string what)
        {
            foreach (int refId in formula.References?.Distinct() ?? [])
            {
                if (!omitted.TryGetValue(refId, out string? caption)) continue;
                string msg = $"The {what} uses the summary '{caption}', which the converted report omits. " +
                    "It keeps its text but no longer refers to that summary.";
                if (mode == LegacyConvertMode.Upgrade) losses.Add(new("Summary", msg));
                else notices.Add(new("Summary", msg));
            }
        }

        // Emit Pool 0..5 records into the FieldManager block.
        using var fm = new MemoryStream();
        fm.Write(NativeFieldPool.BuildHead(
            database: dbEntries.Count,
            formula: formulaEntries.Count + gridOrders.Count,
            special: specialCodes.Count,
            summary: summaryEntries.Count,
            groupName: groupNameEntries.Count + gridNames.Count,
            parameter: paramEntries.Count));

        // Pool 0: Database (115)
        foreach (var (_, _, qeFieldId, col) in dbEntries)
        {
            var storage = DatabaseStorageType(col);
            var schemaCol = new SchemaColumn(qeFieldId, "", col.Name, col.Type, col.ByteLength);
            fm.Write(DatabaseDeclaration(new(schemaCol, storage, 6)));
        }

        // Pool 1: Formulas (119)
        foreach (var (_, field) in formulaEntries)
        {
            NameOmittedUses(field, $"formula '@{field.Name}'");
            fm.Write(EncodeFormula(field, byId));
        }
        foreach (var (field, order) in gridOrders)
            fm.Write(NativeGroupRecords.OrderFormula(field, order.Name[1..]));

        // Pool 2: Special fields (120)
        foreach (byte code in specialCodes)
            fm.Write(blankSpecials[code]);

        // Pool 3: Summaries (127)
        foreach (var (_, field, groupLevel, targetId) in summaryEntries)
        {
            var target = byId[targetId];
            // The grid editor stores counts as Int32 even when the old report
            // used a floating point or currency result for the summary.
            var resultType = groupLevel < 0 && CrossTabCalculation.Find((byte)field.Operation) is { Counts: true }
                ? new NativeDatabaseFields.StorageType(4, 4, 4)
                : StorageTypeForField(field);
            var def = new NativeSummaryDefinition("", checked((byte)field.Operation), 0,
                new NativeSummaryDefinition.Reference(target.Name, target.Pool, target.Slot),
                new NativeSummaryDefinition.Reference("", 0, ushort.MaxValue));
            // A group summary names its level; a grid summary names its grid.
            fm.Write(Frame(127, [.. def.Encode(resultType), .. UInt16(groupLevel < 0 ? 0 : 1),
                .. UInt16(groupLevel < 0 ? LegacyCrossTabPlan.GridNumber : groupLevel)]));
        }

        // Pool 4: GroupNames (121)
        foreach (var (_, field, group) in groupNameEntries)
        {
            int nameWidth = field.Width > 0 ? field.Width : 255;
            int nameBytes = nameWidth * 2;
            var header = Frame(113, [.. String(""), 11, .. UInt16(nameWidth), .. String(""), .. Int32(nameBytes)]);
            fm.Write(Frame(121, [.. header, 0, .. UInt16(group.Index), 0, 0, 0, 1, 0]));
        }
        foreach (var (field, _, axis) in gridNames)
            fm.Write(NativeGroupRecords.NameField(field, LegacyCrossTabPlan.GroupLevel, axis));

        // Pool 5: Parameters (122) + PromptManager
        var promptManager = NativePromptManager.Read(blankPayload, blankRecords, null, out string? pmProblem)
            ?? throw new InvalidDataException(pmProblem ?? "BlankReport has an invalid tag-365 table.");
        for (int slot = 0; slot < paramEntries.Count; slot++)
        {
            var (_, field) = paramEntries[slot];
            if (field.HasUnsupportedDefault)
            {
                string msg = $"Parameter '{field.Name}' has a default value format that could not be decoded and was omitted.";
                if (mode == LegacyConvertMode.Upgrade) losses.Add(new("ParameterDefault", msg));
                else notices.Add(new("ParameterDefault", msg));
            }
            string typeName = ParameterTypeName(field.Type);
            string link = "crobj://{" + DeterministicGuid("RptStudio param link", sourceSha256, slot) + "}";
            string groupId = "crobj://{" + DeterministicGuid("RptStudio param group", sourceSha256, slot) + "}";
            ParameterListValue[] values = field.DefaultValue != null
                ? [new ParameterListValue(field.DefaultValue, null)]
                : [];
            var def = new ParameterDefinition
            {
                Name = field.Name,
                Type = typeName,
                PromptText = field.Alias ?? "",
                AllowCustomValues = true,
                AllowMultipleValues = false,
                ValueKind = "Discrete",
                Values = values,
                DefaultValue = field.DefaultValue,
                ShowOnPanel = "Editable"
            };
            var record = NativeParameterRecord.Create(def, field.Operation, link);
            fm.Write(record.Frame());
            promptManager.Add(def, link, groupId);
        }

        byte[]? promptStream = promptManager.Write(out byte[] table365Data);
        byte[] table365 = Frame(365, table365Data);
        fm.Write(Frame(112, []));

        // Selection formulas (outside the pool)
        byte[] recordSelection = model.SelectionFormulas.Length > 0 && model.Fields.TryGetValue(model.SelectionFormulas[0], out var recSel)
            ? EncodeFormula(recSel, byId, overridePurpose: 1, overrideName: "Record_Selection")
            : EncodeEmptySelection("Record_Selection", 1);
        byte[] groupSelection = model.SelectionFormulas.Length > 1 && model.Fields.TryGetValue(model.SelectionFormulas[1], out var grpSel)
            ? EncodeFormula(grpSel, byId, overridePurpose: 2, overrideName: "Group_Selection")
            : EncodeEmptySelection("Group_Selection", 2);
        foreach (var (index, what) in new[] { (0, "record selection formula"), (1, "group selection formula") })
        {
            if (model.SelectionFormulas.Length > index && model.Fields.TryGetValue(model.SelectionFormulas[index], out var selection))
                NameOmittedUses(selection, what);
        }
        byte[] savedDataSelection = EncodeEmptySelection("Saved Data Selection", 23);

        // The last two entries hold search formulas. They must not become filters.
        foreach (int id in model.SelectionFormulas.Skip(2))
        {
            if (!model.Fields.TryGetValue(id, out var search) || string.IsNullOrWhiteSpace(search.Source))
                continue;
            // A supported report has no place for it: Crystal's own upgrades leave it out.
            string msg = $"The converted report omits the search formula '{search.Name}'. It found records in the " +
                $"Crystal 8.5 preview and never selected rows. Its text: {search.Source.Trim()}";
            if (mode == LegacyConvertMode.Upgrade) losses.Add(new("SearchFormula", msg));
            else notices.Add(new("SearchFormula", msg));
        }

        // Sorts (tag 41, schema 0x0701)
        using var sorts = new MemoryStream();
        int sortCount = 0;
        foreach (var sort in model.Sorts)
        {
            if (omitted.TryGetValue(sort.Field, out string? sorted))
            {
                string msg = $"The converted report omits the sort on the summary '{sorted}', because it omits that summary.";
                if (mode == LegacyConvertMode.Upgrade) losses.Add(new("Summary", msg));
                else notices.Add(new("Summary", msg));
                continue;
            }
            if (!byId.TryGetValue(sort.Field, out var target))
                throw new InvalidDataException("Sort field references an unknown field.");
            if (target.Pool == GroupRanking.SummarySort)
            {
                // Keep the sort reference. A direction alone does not tell us whether
                // the old report ranked all groups or kept only the first or last N.
                string msg = $"Check the group order for '{target.Name}'. The copy keeps the sort reference, " +
                    "but RptStudio cannot verify the order or any limit on the number of groups from the Crystal 8.5 file.";
                if (mode == LegacyConvertMode.Upgrade) losses.Add(new("GroupSort", msg));
                else notices.Add(new("GroupSort", msg));
            }
            if (sort.Order > byte.MaxValue)
                throw new InvalidDataException("Record sort order does not fit in a native byte.");
            byte dir = (byte)sort.Order;
            if (dir > 1)
            {
                string msg = $"Record sort on '{target.Name}' uses unsupported order code {sort.Order}. Converted as ascending.";
                if (mode == LegacyConvertMode.Upgrade) losses.Add(new("SortOrder", msg));
                else notices.Add(new("SortOrder", msg));
                dir = 0;
            }
            sorts.Write(NativeFieldPool.Frame(41, 0x0701, [.. target.Encode(), dir]));
            sortCount++;
        }

        // Variables (tags 278, 280..., 279)
        using var vars = new MemoryStream();
        vars.Write(Frame(278, UInt16(model.Variables.Count)));
        foreach (var v in model.Variables)
        {
            byte kind = checked((byte)v.Type);
            vars.Write(Frame(280, [.. FormulaString.Native(v.Name), kind, 1]));
        }
        vars.Write(Frame(279, []));

        return new(
            fm.ToArray(),
            recordSelection,
            groupSelection,
            savedDataSelection,
            sorts.ToArray(),
            vars.ToArray(),
            table365,
            promptStream,
            byId,
            sortCount)
        {
            CrossTabFields = crossTab == null ? null : new(gridNames[0].Name, gridNames[1].Name,
                gridOrders[0].Order, gridOrders[1].Order, byId[crossTab.Summary]),
            OmittedSummaries = omitted
        };
    }

    // The input that a Crystal 8.5 summary needs beyond its one field, or null.
    // Neither is decoded from the archive (no stored example), so none is guessed.
    private static string? UnreadInput(int operation) => operation switch
    {
        10 or 11 or 12 => "second field",
        14 => "percentile",
        15 or 16 or 18 => "N",
        19 => "percentage base",
        _ => null
    };

    internal static HashSet<int> CollectReferencedFieldIds(LegacyModel model)
    {
        if (model.FieldPools.Length != 6)
            throw new InvalidDataException("Expected six field pools in the Crystal 8.5 field manager.");
        var used = new HashSet<int>();
        foreach (var obj in model.Objects)
        {
            if (obj.Kind == 1 && obj.Field != 0) used.Add(obj.Field);
            else if (obj.Kind == 2)
            {
                foreach (var para in obj.Paragraphs)
                    foreach (var elem in para.Elements)
                        if (elem.Text == null && elem.Field != 0) used.Add(elem.Field);
            }
        }
        foreach (int id in model.FieldPools[1])
        {
            if (model.Fields.TryGetValue(id, out var f) && f.References != null)
                foreach (int r in f.References) used.Add(r);
        }
        foreach (int id in model.SelectionFormulas)
        {
            if (model.Fields.TryGetValue(id, out var f) && f.References != null)
                foreach (int r in f.References) used.Add(r);
        }
        foreach (int id in model.FieldPools[3])
        {
            if (model.Fields.TryGetValue(id, out var f) && f.References is { Length: 3 } refs && refs[1] == 0)
                used.Add(refs[2]);
        }
        foreach (var group in model.Groups.Values) used.Add(group.Field);
        foreach (var sort in model.Sorts) used.Add(sort.Field);
        return used;
    }

    private static byte[] EncodeFormula(LegacyField field, Dictionary<int, FieldRef> byId,
        byte? overridePurpose = null, string? overrideName = null)
    {
        string name = overrideName ?? field.Name;
        var storage = StorageTypeForField(field);
        var header = Frame(113, [.. String(name), storage.Type, .. UInt16(storage.Width), .. String(""), .. Int32(storage.ByteLength)]);

        var deps = new List<FieldRef>();
        if (field.References != null)
        {
            foreach (int refId in field.References)
            {
                if (byId.TryGetValue(refId, out var r)) deps.Add(r);
            }
        }

        using var depsStream = new MemoryStream();
        depsStream.Write(UInt16(deps.Count));
        foreach (var dep in deps) depsStream.Write(dep.Encode());

        string text = field.Source ?? "";
        byte purpose = overridePurpose ?? checked((byte)field.Operation);
        byte[] rest = BuildFormulaFlags(purpose, field.FormulaFlags, deps.Count > 0, text);

        var body = Frame(118, [.. header, .. depsStream.ToArray(), .. String(text), .. rest]);
        return Frame(119, [.. body, .. Int32(0)]);
    }

    private static byte[] EncodeEmptySelection(string name, byte purpose)
    {
        var header = Frame(113, [.. String(name), 8, .. UInt16(2), .. String(""), .. Int32(2)]);
        byte[] rest = new byte[20];
        rest[0] = purpose;
        var body = Frame(118, [.. header, .. UInt16(0), .. String(""), .. rest]);
        return Frame(119, [.. body, .. Int32(0)]);
    }

    private static byte[] BuildFormulaFlags(byte purpose, byte[]? legacyFlags, bool hasDeps, string text)
    {
        var rest = new byte[20];
        rest[0] = purpose;
        if (legacyFlags is { Length: 12 })
        {
            // 8.5 stores 6 little-endian u16 words:
            // w0: sub-purpose (e.g. 0x17 for Currency_Symbol)
            // w1..w5: compiled/evaluation flags mapped into modern u16BE slots.
            ushort w0 = BinaryPrimitives.ReadUInt16LittleEndian(legacyFlags.AsSpan(0, 2));
            ushort w1 = BinaryPrimitives.ReadUInt16LittleEndian(legacyFlags.AsSpan(2, 2));
            ushort w2 = BinaryPrimitives.ReadUInt16LittleEndian(legacyFlags.AsSpan(4, 2));
            ushort w3 = BinaryPrimitives.ReadUInt16LittleEndian(legacyFlags.AsSpan(6, 2));
            ushort w4 = BinaryPrimitives.ReadUInt16LittleEndian(legacyFlags.AsSpan(8, 2));
            ushort w5 = BinaryPrimitives.ReadUInt16LittleEndian(legacyFlags.AsSpan(10, 2));
            rest[1] = (byte)w0;
            BinaryPrimitives.WriteUInt16BigEndian(rest.AsSpan(2, 2), w1);
            BinaryPrimitives.WriteUInt16BigEndian(rest.AsSpan(4, 2), w2);
            BinaryPrimitives.WriteUInt16BigEndian(rest.AsSpan(6, 2), w3);
            BinaryPrimitives.WriteUInt16BigEndian(rest.AsSpan(8, 2), w4);
            BinaryPrimitives.WriteUInt16BigEndian(rest.AsSpan(10, 2), w5);
        }
        else if (purpose == 5 || (hasDeps && text.Length > 0))
        {
            rest[3] = 1;
        }
        return rest;
    }

    private static NativeDatabaseFields.StorageType DatabaseStorageType(LegacyColumn col) => col.Type switch
    {
        11 => new(11, checked((ushort)col.Width), col.ByteLength),
        13 => new(13, 255, 131_070),
        14 => new(14, 255, -1),
        _ => new(checked((byte)col.Type), checked((ushort)col.Width), col.ByteLength)
    };

    private static NativeDatabaseFields.StorageType StorageTypeForField(LegacyField field)
    {
        byte type = checked((byte)field.Type);
        ushort width = field.Width > 0 ? checked((ushort)field.Width) : DefaultWidth(type);
        int byteLength = type switch
        {
            11 => width * 2,
            13 => 131_070,
            14 => -1,
            _ => width
        };
        return new(type, width, byteLength);
    }

    private static ushort DefaultWidth(byte type) => type switch
    {
        0 or 1 or 2 or 3 or 4 or 5 or 9 or 10 => 4,
        6 or 7 or 15 => 8,
        8 => 2,
        11 => 255,
        _ => 8
    };

    private static string ParameterTypeName(int code)
    {
        foreach (var kv in NativeParameterRecord.Native)
            if (kv.Value.Code == code) return kv.Key;
        throw new InvalidDataException($"Unsupported Crystal 8.5 parameter type {code}.");
    }

    private static Dictionary<byte, byte[]> ReadBlankSpecials(List<TslvRecord> blankRecords)
    {
        var result = new Dictionary<byte, byte[]>();
        foreach (var r in blankRecords)
        {
            if (r.Tag != 120 || r.Data.Length < 1) continue;
            byte code = r.Data[^1];
            result[code] = Frame(120, r.Data);
        }
        if (result.Count < 18)
            throw new InvalidDataException("BlankReport does not contain all 18 special field records.");
        return result;
    }

    internal static string SpecialFieldName(byte code) => code switch
    {
        0 => "Print Date",
        1 => "Print Time",
        2 => "Modification Date",
        3 => "Modification Time",
        4 => "Data Date",
        5 => "Data Time",
        6 => "Record Number",
        7 => "Page Number",
        8 => "Group Number",
        9 => "Total Page Count",
        10 => "Report Title",
        11 => "Report Comments",
        12 => "Record Selection Formula",
        13 => "Group Selection Formula",
        14 => "File Path and Name",
        15 => "File Author",
        16 => "File Creation Date",
        17 => "Page N of M",
        _ => throw new InvalidDataException($"Unknown special field code {code}.")
    };

    internal static string SummaryPrefix(int operation)
    {
        if (GroupSummaryFunction.All.FirstOrDefault(f => f.Operation == operation) is { } function)
            return function.Prefix + " of ";
        return operation switch
        {
            10 => "Correlation of ",
            11 => "Covariance of ",
            12 => "Weighted Average of ",
            13 => "Median of ",
            14 => "Percentile of ",
            15 => "Nth Largest of ",
            16 => "Nth Smallest of ",
            17 => "Mode of ",
            18 => "Nth Most Frequent of ",
            19 => "Percentage of ",
            _ => throw new InvalidDataException($"Unsupported Crystal 8.5 summary operation {operation}.")
        };
    }

    private static string DeterministicGuid(string label, ReadOnlySpan<byte> sourceSha256, int slot)
    {
        byte[] prefix = Encoding.UTF8.GetBytes(label);
        byte[] input = new byte[prefix.Length + sourceSha256.Length + 4];
        prefix.CopyTo(input, 0);
        sourceSha256.CopyTo(input.AsSpan(prefix.Length));
        BinaryPrimitives.WriteInt32BigEndian(input.AsSpan(prefix.Length + sourceSha256.Length), slot);
        byte[] hash = SHA256.HashData(input);
        byte[] guidBytes = hash[..16];
        guidBytes[6] = (byte)((guidBytes[6] & 0x0f) | 0x50);
        guidBytes[8] = (byte)((guidBytes[8] & 0x3f) | 0x80);
        return new Guid(guidBytes).ToString("D").ToUpperInvariant();
    }
}
