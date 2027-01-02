using System.Security.Cryptography;
using System.Text;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser.Chunks;
using Majorsilence.Crystal.Parser.Sections;
using OpenMcdf;
using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Core.Legacy85;

internal enum LegacyConvertMode
{
    Display,
    Upgrade
}

internal sealed record LegacyPlaceholder(
    int SectionIndex,
    string SectionName,
    string Kind,
    string? Title,
    ObjectBounds Bounds);

internal sealed record LegacyConversionNotice(string Kind, string Message);
internal sealed record LegacyConversionLoss(string Kind, string Message);

internal sealed record LegacyConversionResult(
    LegacyConvertMode Mode,
    byte[] Bytes,
    IReadOnlyList<LegacyPlaceholder> Placeholders,
    IReadOnlyList<LegacyConversionNotice> Notices,
    IReadOnlyList<LegacyConversionLoss> Losses)
{
    // Display reports omissions as notices. Only Upgrade checks for losses.
    internal bool Lossless => Mode == LegacyConvertMode.Upgrade && Losses.Count == 0;
}

// Converts a Crystal Reports 8.5 (schema 0 MFC archive) .rpt into a Schema-7
// OLE compound .rpt that ReportDocument.Open, NativeSection, ControlRecord,
// NativeGroupInsertion, NativeGroupSummary, and NativePromptManager accept.
internal static class LegacyConverter
{
    // A damaged file can hold thousands of entries. The review stays readable.
    private const int MaxUnreadMessages = 20;
    private static readonly DateTime DefaultSavedAt = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly Lazy<BlankTemplate> Template = new(LoadBlankTemplate);

    internal static LegacyConversionResult Convert(
        ReadOnlySpan<byte> legacyRpt,
        LegacyConvertMode mode = LegacyConvertMode.Display,
        DateTime? savedAt = null)
    {
        if (legacyRpt.Length > ReportDocument.MaxFileSize)
            throw new InvalidDataException("The Crystal 8.5 report exceeds the maximum supported size.");

        byte[] sourceBytes = legacyRpt.ToArray();
        byte[] sourceSha256 = SHA256.HashData(sourceBytes);

        LegacyModel model;
        LegacyDatabase database;
        byte[]? summaryInfo;
        List<string> unread;
        var templates = new Dictionary<int, byte[]>();
        using (var input = new MemoryStream(sourceBytes, writable: false))
        using (var root = RootStorage.Open(input))
        {
            if (!root.TryOpenStream("Contents", out var contentsStream))
                throw new InvalidDataException("The Crystal 8.5 report is missing its Contents stream.");
            byte[] contents;
            using (contentsStream)
            {
                if (contentsStream.Length > ReportDocument.MaxFileSize)
                    throw new InvalidDataException("The Crystal 8.5 Contents stream is too large.");
                contents = new byte[(int)contentsStream.Length];
                contentsStream.ReadExactly(contents);
            }

            if (!LegacyLayoutReader.EmptySectionStreams(root))
                throw new InvalidDataException("This Crystal 8.5 report contains non-empty auxiliary section streams that cannot be converted.");

            var encoding = LegacyArchive.ArchiveEncoding(root);
            model = LegacyGrammar.Read(contents, encoding);
            database = LegacyLayoutReader.Database(root, encoding)
                ?? throw new InvalidDataException("The Crystal 8.5 report has no Database (TLV) stream.");

            int[] chartTemplates = [.. model.Objects.Where(o => o.Chart != null).Select(o => o.Chart!.Definition.Template).Distinct()];
            unread = UnreadEntries(root, chartTemplates);
            foreach (int number in chartTemplates)
            {
                if (!root.TryOpenStream($"CHART {number}l", out var templateStream)) continue;
                using (templateStream)
                {
                    if (templateStream.Length is > 0 and <= LegacyChartTemplate.MaxSize)
                    {
                        templates[number] = new byte[(int)templateStream.Length];
                        templateStream.ReadExactly(templates[number]);
                    }
                }
            }

            summaryInfo = SummaryInfoParser.Read(root);
        }

        var blank = Template.Value;
        var placeholders = new List<LegacyPlaceholder>();
        var notices = new List<LegacyConversionNotice>();
        var losses = new List<LegacyConversionLoss>();
        if (summaryInfo == null)
        {
            const string message = "The file's properties (title, author and comments) cannot be read. The new file has none.";
            if (mode == LegacyConvertMode.Upgrade) losses.Add(new("FileProperties", message));
            else notices.Add(new("FileProperties", message));
        }
        foreach (string message in unread)
        {
            if (mode == LegacyConvertMode.Upgrade) losses.Add(new("UnreadStream", message));
            else notices.Add(new("UnreadStream", message));
        }

        // 1. Build QESession and tag-351 connector.
        var qe = QuerySessionWriter.Build(database);
        foreach (var link in database.Links)
        {
            foreach (var key in link.Keys)
            {
                if (!key.Inferred) continue;
                string message = $"Link {link.From}.{key.From} -> {link.To}.{key.To} was matched by column position because the target column name differs.";
                if (mode == LegacyConvertMode.Upgrade) losses.Add(new("InferredLink", message));
                else notices.Add(new("InferredLink", message));
            }
        }

        // 2. Build field manager, selection formulas, sorts, variables, and PromptManager.
        // An unsupported cross-tab has no plan; its section reports the omission.
        var (crossTab, crossTabProblem) = LegacyCrossTabPlan.Read(model);
        var fields = new LegacyPrintFields(model, qe, crossTab);
        if (crossTab != null && fields.GridProblem(crossTab.Rows.Field, crossTab.Columns.Field, crossTab.Measure) is { } problem)
        {
            crossTabProblem = problem;
            crossTab = null;
            // The omitted grid no longer contributes fields to the dataset.
            fields = new LegacyPrintFields(model, qe, null);
        }
        var fm = LegacyFieldManagerWriter.Build(model, qe, blank.ContentsPayload, blank.Records, sourceSha256, mode, notices, losses,
            crossTab, fields.Referenced);

        // 3. Build areas, sections, and placed objects.
        var charts = LegacyChartWriter.Plan(model, fm, templates, fields);
        byte[] bands = LegacyRecords.BuildBands(model, fm, charts, mode, placeholders, notices, losses, crossTab, crossTabProblem);

        if (model.Guides.Count > 0)
            notices.Add(new("Guidelines", $"{model.Guides.Count} design guideline(s) from the Crystal 8.5 ruler were omitted."));

        // 4. Assemble Contents payload in exact Schema-7 record order.
        DateTime stamp = savedAt ?? DefaultSavedAt;
        using var payloadStream = new MemoryStream();
        payloadStream.Write(LegacyRecords.BuildHeader100(stamp));
        payloadStream.Write(LegacyRecords.BuildSetup102(blank.Tag102, model.Margins, model.Groups.Count, fm.SortCount));
        payloadStream.Write(qe.BuildConnector351(blank.Tag351Tail47));
        payloadStream.Write(blank.Tag1);
        payloadStream.Write(blank.Tag2);
        payloadStream.Write(fm.Table365);
        payloadStream.Write(fm.FieldManagerBlock);
        payloadStream.Write(blank.Tag108);
        payloadStream.Write(fm.RecordSelectionRecord);
        payloadStream.Write(fm.GroupSelectionRecord);
        payloadStream.Write(fm.SortRecords);
        payloadStream.Write(bands);
        payloadStream.Write(LegacyRecords.BuildEmptyGuidelines());
        payloadStream.Write(LegacyRecords.BuildOptions352());
        payloadStream.Write(fm.SavedDataSelectionRecord);
        payloadStream.Write(LegacyRecords.BuildPageSize398(blank.Tag398, model.Printer, mode, notices, losses));
        payloadStream.Write(blank.TailBeforeVariables);
        payloadStream.Write(fm.VariableBlock);
        payloadStream.Write(blank.Tag277);
        payloadStream.Write(LegacyRecords.BuildModClock322(stamp));
        payloadStream.Write(blank.Tag362);
        payloadStream.Write(blank.Tag363);
        payloadStream.Write(LegacyRecords.BuildFlag379());
        payloadStream.Write(blank.Tag380);
        payloadStream.Write(blank.Tag101);

        byte[] payload = payloadStream.ToArray();
        TextRecord.ValidateFrames(payload);

        // 5. Encrypt Contents and QESession with deterministic non-degenerate IVs.
        byte[] contentsIv = DeriveIv("RptStudio upgrade 1", sourceSha256);
        byte[] qeIv = DeriveIv("RptStudio qesession 1", sourceSha256);
        byte[] encryptedContents = ContentsCodec.Mint(payload, blank.ContentsEnvelope, contentsIv);
        byte[] encryptedQe = ContentsCodec.EncodeQuerySession(qe.Payload, blank.QueryEnvelope, qeIv);

        // 6. Write OLE compound file with deterministic timestamps.
        using var output = new MemoryStream();
        using (var storage = RootStorage.Create(output, OpenMcdf.Version.V3, StorageModeFlags.LeaveOpen))
        {
            WriteStream(storage, "Contents", encryptedContents);
            WriteStream(storage, "QESession", encryptedQe);
            WriteStream(storage, "ReportInfo", blank.ReportInfo);
            if (fm.PromptManagerStream != null)
                WriteStream(storage, "PromptManager", fm.PromptManagerStream);
            // A chart template has no header of its own. It is read with the key
            // and IV of the Contents stream beside it.
            foreach (string name in charts.Values.Where(c => c.Retained).Select(c => c.StreamName))
                WriteStream(storage, name, ContentsCodec.Mint(LegacyChartTemplate.BuildVerticalBar(),
                    blank.ContentsEnvelope, contentsIv)[ContentsCodec.HeaderSize..]);
            if (summaryInfo is { Length: > 0 })
                WriteStream(storage, SummaryInfoParser.StreamName, summaryInfo);
            storage.ModifiedTime = stamp;
        }

        return new(mode, output.ToArray(), placeholders, notices, losses);
    }

    // Describes the root entries that the conversion neither reads nor checks. What they
    // hold is unknown, so the message gives only the name and the size.
    private static List<string> UnreadEntries(Storage root, int[] chartTemplates)
    {
        // Damaged summary information and unusable chart templates have their own messages.
        var handled = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Contents", "Database (TLV)", SummaryInfoParser.StreamName
        };
        foreach (int number in chartTemplates) handled.Add($"CHART {number}l");

        // EmptySectionStreams has already refused a "Contents SS" stream with data.
        // An empty stream has nothing to lose.
        var entries = root.EnumerateEntries()
            .Where(e => !handled.Contains(e.Name) &&
                !e.Name.StartsWith("Contents SS ", StringComparison.OrdinalIgnoreCase) &&
                (e.Type == EntryType.Storage || e.Length != 0))
            .OrderBy(e => e.Name, StringComparer.Ordinal)
            .ToArray();
        var messages = entries.Take(MaxUnreadMessages).Select(e => e.Type == EntryType.Storage
            ? $"The converted report omits the storage '{Printable(e.Name)}' and its contents. RptStudio does not read it."
            : $"The converted report omits the stream '{Printable(e.Name)}' ({e.Length} bytes). RptStudio does not read it.").ToList();
        if (entries.Length > MaxUnreadMessages)
            messages.Add($"The converted report omits {entries.Length - MaxUnreadMessages} more stream(s) or storage(s) that RptStudio does not read.");
        return messages;

        // Names of standard property streams start with a control character.
        static string Printable(string name) =>
            string.Concat(name.Select(c => c is >= ' ' and <= '~' ? c.ToString() : $"\\u{(int)c:X4}"));
    }

    private static void WriteStream(RootStorage storage, string name, byte[] data)
    {
        using var stream = storage.CreateStream(name);
        stream.Write(data);
    }

    internal static byte[] DeriveIv(string domain, ReadOnlySpan<byte> sourceSha256)
    {
        byte[] prefix = Encoding.UTF8.GetBytes(domain);
        byte[] input = new byte[prefix.Length + sourceSha256.Length + 1];
        prefix.CopyTo(input, 0);
        sourceSha256.CopyTo(input.AsSpan(prefix.Length));
        for (byte counter = 0; ; counter++)
        {
            input[^1] = counter;
            byte[] hash = SHA256.HashData(input);
            var iv = hash[..16];
            if (iv.AsSpan().IndexOfAnyExcept((byte)0x00) >= 0 &&
                iv.AsSpan().IndexOfAnyExcept((byte)0xff) >= 0)
                return iv;
        }
    }

    private sealed class BlankTemplate
    {
        public required byte[] ContentsEnvelope { get; init; }
        public required byte[] ContentsPayload { get; init; }
        public required List<TslvRecord> Records { get; init; }
        public required byte[] QueryEnvelope { get; init; }
        public required byte[] ReportInfo { get; init; }
        public required byte[] Tag351Tail47 { get; init; }
        public required TslvRecord Tag102 { get; init; }
        public required TslvRecord Tag398 { get; init; }
        public required byte[] Tag1 { get; init; }
        public required byte[] Tag2 { get; init; }
        public required byte[] Tag108 { get; init; }
        public required byte[] TailBeforeVariables { get; init; }
        public required byte[] Tag277 { get; init; }
        public required byte[] Tag362 { get; init; }
        public required byte[] Tag363 { get; init; }
        public required byte[] Tag380 { get; init; }
        public required byte[] Tag101 { get; init; }
    }

    private static BlankTemplate LoadBlankTemplate()
    {
        byte[] blankBytes = ReportDocument.CreateBlank();
        using var stream = new MemoryStream(blankBytes, writable: false);
        using var root = RootStorage.Open(stream);

        byte[] ReadAll(string name)
        {
            using var s = root.OpenStream(name);
            var buf = new byte[(int)s.Length];
            s.ReadExactly(buf);
            return buf;
        }

        byte[] contentsEnvelope = ReadAll("Contents");
        byte[] qeEnvelope = ReadAll("QESession");
        byte[] reportInfo = ReadAll("ReportInfo");
        byte[] payload = ContentsCodec.Decode(contentsEnvelope);
        var records = TslvReader.ReadAll(payload);

        byte[] RawRecord(int tag)
        {
            int idx = records.FindIndex(r => r.Tag == tag);
            if (idx < 0) throw new InvalidDataException($"BlankReport is missing tag {tag}.");
            int start = records[idx].StreamOffset;
            int end = idx + 1 < records.Count ? records[idx + 1].StreamOffset : payload.Length;
            return payload[start..end];
        }

        var r351 = records.Single(r => r.Tag == 351);
        if (r351.Data.Length != 51)
            throw new InvalidDataException("Unexpected BlankReport tag-351 length.");

        // Slice [tag 399 .. tag 276] inclusive (399, 393, 395/396x3, 394, 103, 276).
        int start399 = records.Single(r => r.Tag == 399).StreamOffset;
        int idx278 = records.FindIndex(r => r.Tag == 278);
        if (idx278 <= 0 || records[idx278 - 1].Tag != 276)
            throw new InvalidDataException("Unexpected BlankReport tail sequence before tag 278.");
        byte[] tailBeforeVars = payload[start399..records[idx278].StreamOffset];

        return new BlankTemplate
        {
            ContentsEnvelope = contentsEnvelope,
            ContentsPayload = payload,
            Records = records,
            QueryEnvelope = qeEnvelope,
            ReportInfo = reportInfo,
            Tag351Tail47 = r351.Data[4..],
            Tag102 = records.Single(r => r.Tag == 102),
            Tag398 = records.Single(r => r.Tag == 398),
            Tag1 = RawRecord(1),
            Tag2 = RawRecord(2),
            Tag108 = RawRecord(108),
            TailBeforeVariables = tailBeforeVars,
            Tag277 = RawRecord(277),
            Tag362 = RawRecord(362),
            Tag363 = RawRecord(363),
            Tag380 = RawRecord(380),
            Tag101 = RawRecord(101)
        };
    }
}
