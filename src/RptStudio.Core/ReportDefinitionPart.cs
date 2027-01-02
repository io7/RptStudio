using System.Security.Cryptography;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser.Chunks;
using OpenMcdf;

namespace RptStudio.Core;

internal sealed class ReportDefinitionPart
{
    public required string Scope { get; init; }
    public required byte[] Envelope { get; init; }
    public required byte[] Payload { get; init; }
    /// <summary>The stored PromptManager stream of this design, or null when it has none.</summary>
    public byte[]? PromptManager { get; init; }
    public required List<TslvRecord> Records { get; init; }
    public required List<ControlRecord> Controls { get; init; }
    public required List<NativeOlapGrid> OlapGrids { get; init; }
    public required Dictionary<int, NativeSection> WritableSections { get; init; }
    public required NativeDatabaseFields DatabaseFields { get; init; }
    public required IReadOnlyDictionary<string, int> DatabaseTypes { get; init; }
    internal IReadOnlyDictionary<string, int> ScriptTypes { get; set; } = new Dictionary<string, int>();
    public NativeReportFields ReportFields { get; set; } = new();
    public NativeGroupInsertion? GroupInsertion { get; set; }
    internal NativeRecordSorts? RecordSortWriter { get; set; }
    public NativeGroupSummary? SummaryPool { get; set; }
    public Dictionary<string, (int Level, int FooterSection)> SummaryTargets { get; } = [];
    /// <summary>The layout section that receives a total over the whole report, when one can.</summary>
    public int? ReportSummaryFooter { get; set; }
    public Dictionary<string, NativeGroupOrder> GroupOrders { get; } = [];
    public Dictionary<string, int> GroupIntervals { get; } = [];
    // The interval each group of the report model groups by, by group id.
    internal Dictionary<string, string> GroupConditions { get; } = [];
    // The records of the groups that can get another order, by their place in Records.
    internal Dictionary<string, (int Record, NativeGroupCondition Condition, int? SortOffset)> GroupOrderRecords { get; } = [];
    internal Dictionary<string, NativeGroupRank> GroupRanks { get; } = [];
    internal Dictionary<string, NativeGroupRank.SortChange> GroupRankSorts { get; } = [];
    public Dictionary<string, int> RecordSortOrders { get; } = [];
    public bool HasSavedRecords { get; init; }
    internal bool HasSubreportRepair { get; private init; }
    internal bool HasPendingRepair { get; private init; }
    public Dictionary<int, ReportDefinitionPart> Children { get; } = [];
    public Dictionary<int, PictureResource> Pictures { get; } = [];
    public List<NativeFormula?> CustomFunctions { get; private init; } = [];
    public List<NativeFormula?> Formulas { get; private init; } = [];
    public Dictionary<ControlRecord, NativeFormula> Conditions { get; private init; } = [];
    public Dictionary<ControlRecord, List<NativeFormatRule>> ObjectFormatRules { get; private set; } = [];

    internal void ReadFieldsAndFormatRules(ReportDefinition report)
    {
        ReportFields = NativeReportFields.Read(this, report);
        ObjectFormatRules = NativeConditions.ReadObjectFormatRules(this);
    }

    internal byte? FieldType(ControlRecord control)
    {
        if (control.Reference?.StartsWith('@') == true)
            return Formulas.OfType<NativeFormula>().FirstOrDefault(f => f.Purpose == 0 &&
                f.Name.Equals(control.Reference[1..], StringComparison.OrdinalIgnoreCase))?.ResultCode;
        return ReportFields.SpecialFunction(control.SpecialFieldSlot, control.Reference)?.Type ??
            ReportFields.GridType(control.GridField) ?? DatabaseFields.FindDeclared(control.Reference)?.NativeType?.Type ??
            ReportFields.LinkSources.FirstOrDefault(f => f.Source.Equals(control.Reference, StringComparison.OrdinalIgnoreCase))?.Type;
    }
    public required Dictionary<int, TslvRecord> SectionFormats { get; init; }
    public Dictionary<int, NativeConditions.AreaPagingFlags> AreaPaging { get; private init; } = [];
    public Dictionary<int, List<NativeFormatRule>> SectionFormatRules { get; private init; } = [];

    private Dictionary<int, int> conditionUses = [];
    internal bool IsShared(NativeFormula formula) => conditionUses.GetValueOrDefault(formula.Ordinal) > 1;

    internal IEnumerable<NativeFormatRule> AllFormatRules() =>
        ObjectFormatRules.Values.SelectMany(list => list).Concat(SectionFormatRules.Values.SelectMany(list => list))
            .Where(rule => !IsShared(rule.Formula));

    internal IEnumerable<ReportDefinitionPart> Parts() => Children.Values.SelectMany(c => c.Parts()).Prepend(this);

    // Only design streams referenced by an actual placement enter the parser's working file.
    public static ReportDefinitionPart Read(Storage source, Storage projection, string scope, int depth,
        int maxInput, ref int expanded, ref int parts, ref int schemaBudget, ref int pictureBudget, bool readDefinitions = true,
        bool rootRepair = false)
    {
        if (++parts > 128) throw new InvalidDataException("The report contains too many embedded designs.");
        if (!source.TryOpenStream("Contents", out var contents)) throw new InvalidDataException("The file has no Crystal Reports Contents stream.");
        byte[] encoded;
        using (contents)
        {
            if (contents.Length > maxInput) throw new InvalidDataException("Invalid Contents stream size.");
            encoded = new byte[(int)contents.Length];
            contents.ReadExactly(encoded);
        }
        var payload = ContentsCodec.Decode(encoded);
        byte[]? prompts = null;
        // Only parameter authoring reads the PromptManager stream. A stream that cannot be read leaves the parameters read-only;
        // it never stops an open or a print (R-004 review RS-2: main opens such files, and SP40 loads some of them).
        try
        {
            if (readDefinitions && source.TryOpenStream("PromptManager", out var promptStream))
            {
                using (promptStream)
                {
                    if (promptStream.Length > maxInput) throw new InvalidDataException("Invalid PromptManager stream size.");
                    prompts = new byte[(int)promptStream.Length];
                    promptStream.ReadExactly(prompts);
                }
            }
        }
        catch (Exception e) when (e is InvalidDataException or FileFormatException or IOException or ArgumentException or InvalidOperationException
                                      or OverflowException)
        {
            prompts = null;
        }
        const int expandedLimit = 64 * 1024 * 1024;
        if (payload.Length > expandedLimit - expanded) throw new InvalidDataException("The combined report designs exceed 64 MiB.");
        TextRecord.ValidateFrames(payload);
        var chunks = TslvReader.ReadAll(payload);
        byte[] originalPayload = payload;
        if (RepairPreviousBlank(source, encoded, payload, chunks) is { } blank)
        {
            payload = blank;
            chunks = TslvReader.ReadAll(payload);
        }
        if (NativeGroupRecords.RepairPreviousConditions(payload, chunks) is { } groups)
        {
            payload = groups;
            chunks = TslvReader.ReadAll(payload);
        }
        var subreports = scope.Length == 0 ? NativeSubreportDirectory.RepairPrevious(source, payload, chunks) : null;
        if (subreports != null)
        {
            payload = subreports;
            chunks = TslvReader.ReadAll(payload);
        }
        expanded += payload.Length;
        if (expanded > expandedLimit) throw new InvalidDataException("The combined report designs exceed 64 MiB.");
        if (payload != originalPayload) encoded = ContentsCodec.Encode(payload, encoded);
        var olap = NativeOlapGrid.Read(payload, chunks);
        var controls = ControlRecord.Read(payload, chunks, scope, olap);
        var schema = SavedDatabaseSchema.Read(source, maxInput, ref schemaBudget);
        var databaseFields = NativeDatabaseFields.Read(payload, chunks, controls, schema);
        var formulas = NativeFormula.Read(payload, chunks);
        var (sectionFormats, areaPaging) = NativeConditions.SectionFormats(chunks);
        bool hasSavedRecords = source.EnumerateEntries().Any(e => e.Name.StartsWith("SavedRecordsStream", StringComparison.Ordinal));
        var part = new ReportDefinitionPart { Scope = scope, Envelope = encoded, Payload = payload, PromptManager = prompts, HasSavedRecords = hasSavedRecords, HasSubreportRepair = subreports != null,
            HasPendingRepair = rootRepair || payload != originalPayload,
            Records = chunks, Controls = controls, OlapGrids = olap, DatabaseFields = databaseFields,
            DatabaseTypes = FormulaNulls.DatabaseTypes(schema, databaseFields), WritableSections = NativeSection.Read(payload, chunks),
            CustomFunctions = NativeFormula.Read(payload, chunks, 335), Formulas = formulas, conditionUses = NativeConditions.CountUses(chunks),
            Conditions = NativeConditions.ReadSuppression(chunks, controls, formulas),
            SectionFormats = sectionFormats, AreaPaging = areaPaging,
            SectionFormatRules = NativeConditions.ReadSectionFormatRules(sectionFormats, scope, formulas) };
        using (var stream = projection.CreateStream("Contents")) NativeOlapGrid.WriteProjection(stream, payload, chunks, olap);
        foreach (int index in part.Controls.Select(c => c.Embedding).OfType<int>().Where(i => i >= 0).Distinct())
        {
            if (source.TryOpenStorage(FormattableString.Invariant($"Embedding {index}"), out var storage))
            {
                if (pictureBudget <= 0) throw new InvalidDataException("The combined embedded pictures exceed 32 MiB.");
                var resource = PictureResource.Read(storage, Math.Min(maxInput, pictureBudget));
                pictureBudget -= resource.BudgetLength;
                if (pictureBudget < 0) throw new InvalidDataException("The combined embedded pictures exceed 32 MiB.");
                part.Pictures.Add(index, resource);
            }
        }
        if (depth >= 3) return part;
        foreach (int index in part.Controls.Select(c => c.Subdocument).OfType<int>().Where(i => i >= 0).Distinct())
        {
            string name = "Subdocument " + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!source.TryOpenStorage(name, out var child) || !child.TryOpenStream("Contents", out var childContents)) continue;
            // An unrelated or older child format can stay opaque while the parent is edited.
            using (childContents)
            {
                byte[] header = new byte[Math.Min(35L, childContents.Length)];
                childContents.ReadExactly(header);
                if (!ContentsCodec.SupportsHeader(header)) continue;
            }
            part.Children[index] = Read(child, projection.CreateStorage(name), scope + "/" + index, depth + 1, maxInput, ref expanded, ref parts,
                ref schemaBudget, ref pictureBudget, readDefinitions, rootRepair || part.HasSubreportRepair);
        }
        return part;
    }

    // Versions through 0.3.79 removed the sample's database but left its connector ID in DataInterface.
    // Keep the original compound file for unmodified saves. Actual edits use this corrected working layout.
    private static byte[]? RepairPreviousBlank(Storage source, byte[] envelope, byte[] payload, List<TslvRecord> records)
    {
        if (envelope.AsSpan(16, 16).ContainsAnyExcept((byte)0xff)) return null;
        var connector = records.FirstOrDefault(r => r.Tag == 351);
        if (connector is not { Schema: 0x0700, Data.Length: 55 } || connector.Data is not [0, 1, 0, 0, 0, 47, ..] ||
            !payload.AsSpan(connector.StreamOffset, 4).SequenceEqual(new byte[] { 0xf9, 0x5f, 7, 0 }) ||
            records.Any(r => r.Tag == 115) || !source.TryOpenStream("QESession", out var session)) return null;
        using (session)
        {
            // The shipped template always had this exact 64-byte empty QESession.
            if (session.Length != 64 || Convert.ToHexString(SHA256.HashData(session)) !=
                "48510CBD07BA8DB6EA5D204EEAF2EEFF5359F37651D174EABF61DA5E3E589DBD") return null;
        }
        int start = connector.StreamOffset;
        var empty = NativeControlWriter.Frame(351, [0, 0, .. connector.Data.AsSpan(6)]);
        return [.. payload.AsSpan(0, start), .. empty, .. payload.AsSpan(start + 8 + connector.Data.Length)];
    }

    public byte[] EncodeChanges(IReadOnlyDictionary<ControlRecord, ObjectBounds> bounds,
        IReadOnlyDictionary<ControlRecord, string> labels, IReadOnlyDictionary<ControlRecord, CrossTabOptions> grids, Dictionary<ControlRecord, string> bindings,
        Dictionary<ControlRecord, ReportFont> fonts, Dictionary<NativeGroupOrder, string> orders, IReadOnlyDictionary<int, byte> intervals,
        Dictionary<NativeFormula, (string Text, IReadOnlyList<FormulaDependency> Dependencies)>? conditions = null,
        Dictionary<ControlRecord, DrawingStyle>? drawingStyles = null, IReadOnlyDictionary<int, byte>? recordSortOrders = null)
    {
        byte[] bytes = (byte[])Payload.Clone();
        foreach (var (control, style) in drawingStyles ?? []) control.Drawing!.Write(bytes, style);
        foreach (var (group, order) in orders) group.Write(bytes, order);
        foreach (var (offset, interval) in intervals) bytes[offset] = (byte)(229 ^ interval);
        if (recordSortOrders != null)
            foreach (var (offset, direction) in recordSortOrders) bytes[offset] = (byte)(41 ^ direction);
        var replacements = new SortedDictionary<int, (int End, Action<Stream> Write)>();
        foreach (var (control, box) in bounds)
        {
            var wrapper = Records[control.Start];
            if (box.Width != control.Bounds.Width || box.Height != control.Bounds.Height)
            {
                if (NativePictureFormat.Read(this, control) is { } picture) picture.Resize(bytes, control.Bounds, box);
                else NativePictureFormat.ResizeObject(this, control, bytes, box);
            }
            if (control.SetBounds(bytes, wrapper, box) is { } resized)
                replacements.Add(wrapper.StreamOffset, (wrapper.StreamOffset + 8 + wrapper.Data.Length, output => output.Write(resized)));
        }
        foreach (var (control, options) in grids) control.SetGrid(bytes, options);
        using var updated = new MemoryStream();
        int cursor = 0;
        foreach (var (control, text) in labels)
        {
            if (control.Caption is { } caption)
            {
                string[] lines = text.Split('\n');
                if (lines.Length != caption.Count) control.SetParagraphCount(bytes, lines.Length);
                fonts.TryGetValue(control, out var font);
                replacements.Add(caption.Start, (caption.End, output => caption.Write(output, bytes, lines, font)));
                continue;
            }
            if (!TextRecord.IsSupported(text))
                throw new ArgumentException("This text record only supports a single line of BMP characters.");
            var run = control.Label!;
            replacements.Add(run.Offset, (run.End, output => run.Write(output, bytes, text)));
        }
        var donors = Controls.Where(c => c.BindingTailAt >= 0).ToLookup(c => c.Reference);
        foreach (var (control, style) in fonts)
            foreach (var font in control.Fonts)
            {
                if (labels.ContainsKey(control) && control.Caption is { } caption &&
                    font.Face.Offset >= caption.Start && font.Face.Offset < caption.End) continue;
                replacements.Add(font.Face.Offset, (font.Face.End, output => font.Write(output, bytes, style)));
            }
        foreach (var (control, source) in bindings)
        {
            var candidate = donors[source].First();
            var record = Records[control.Start];
            var donor = Records[candidate.Start].Data.AsMemory(candidate.BindingTailAt).ToArray();
            int header = record.StreamOffset;
            replacements.Add(header, (header + 8 + record.Data.Length, output =>
            {
                output.Write(bytes, header, 4);
                Span<byte> length = stackalloc byte[4];
                System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(length, control.BindingTailAt + donor.Length);
                output.Write(length);
                output.Write(bytes, header + 8, control.BindingTailAt);
                foreach (byte b in donor) output.WriteByte((byte)(b ^ 159));
            }));
        }
        foreach (var (formula, (text, dependencies)) in conditions ?? [])
            replacements.Add(formula.Wrapper.StreamOffset, (formula.End, output => formula.Write(output, bytes, text, dependencies)));
        foreach (var (offset, replacement) in replacements)
        {
            updated.Write(bytes, cursor, offset - cursor);
            replacement.Write(updated);
            cursor = replacement.End;
            if (updated.Length > ContentsCodec.MaxPayloadSize) throw new InvalidDataException("The edited report exceeds the supported layout size.");
        }
        updated.Write(bytes, cursor, bytes.Length - cursor);
        if (updated.Length > ContentsCodec.MaxPayloadSize) throw new InvalidDataException("The edited report exceeds the supported layout size.");
        byte[] finalPayload = updated.ToArray();
        TextRecord.ValidateFrames(finalPayload);
        return ContentsCodec.Encode(finalPayload, Envelope);
    }

    public void StoreChanges(Storage storage, DesignChanges edits)
    {
        var moves = Controls.Where(c => edits.Bounds.ContainsKey(c.Id)).ToDictionary(c => c, c => edits.Bounds[c.Id]);
        var texts = Controls.Where(c => edits.Labels.ContainsKey(c.Id)).ToDictionary(c => c, c => edits.Labels[c.Id]);
        var grids = Controls.Where(c => edits.Grids.ContainsKey(c.Id)).ToDictionary(c => c, c => edits.Grids[c.Id]);
        var bindings = Controls.Where(c => edits.Bindings.ContainsKey(c.Id)).ToDictionary(c => c, c => edits.Bindings[c.Id]);
        var fonts = Controls.Where(c => edits.Fonts.ContainsKey(c.Id)).ToDictionary(c => c, c => edits.Fonts[c.Id]);
        var drawingStyles = Controls.Where(c => edits.DrawingStyles.ContainsKey(c.Id)).ToDictionary(c => c, c => edits.DrawingStyles[c.Id]);
        var orders = GroupOrders.Where(p => edits.GroupOrders.ContainsKey(p.Key)).ToDictionary(p => p.Value, p => edits.GroupOrders[p.Key]);
        var intervals = GroupIntervals.Where(p => edits.GroupIntervals.ContainsKey(p.Key)).ToDictionary(p => p.Value,
            p => checked((byte)NativeGroupRecords.IntervalOrdinal(edits.GroupIntervals[p.Key])));
        var recordSortOrders = RecordSortOrders.Where(p => edits.RecordSortOrders.ContainsKey(p.Key)).ToDictionary(p => p.Value,
            p => (byte)(edits.RecordSortOrders[p.Key] == "Descending" ? 1 : 0));
        var conditions = Conditions.Where(p => edits.SuppressFormulas.ContainsKey(p.Key.Id))
            .ToDictionary(p => p.Value, p => (edits.SuppressFormulas[p.Key.Id], edits.ConditionDependencies[p.Key.Id]));
        foreach (var rule in AllFormatRules().Where(r => edits.FormatFormulas.ContainsKey(r.Id)))
            conditions[rule.Formula] = (edits.FormatFormulas[rule.Id], edits.FormatDependencies[rule.Id]);
        if (bindings.Count > 0 || moves.Count > 0 || texts.Count > 0 || grids.Count > 0 || fonts.Count > 0 || drawingStyles.Count > 0 || orders.Count > 0 || intervals.Count > 0 || recordSortOrders.Count > 0 || conditions.Count > 0)
        {
            var bytes = EncodeChanges(moves, texts, grids, bindings, fonts, orders, intervals, conditions, drawingStyles, recordSortOrders);
            using var target = storage.OpenStream("Contents");
            target.SetLength(bytes.Length);
            target.Position = 0;
            target.Write(bytes);
        }
        foreach (var (index, child) in Children)
            child.StoreChanges(storage.OpenStorage("Subdocument " + index.ToString(System.Globalization.CultureInfo.InvariantCulture)), edits);
    }
}
