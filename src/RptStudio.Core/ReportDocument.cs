using Majorsilence.Crystal.Parser;
using OpenMcdf;

namespace RptStudio.Core;

/// <summary>An in-memory Crystal report. Each save starts from the original compound file.</summary>
public sealed class ReportDocument
{
    public const int MaxFileSize = 16 * 1024 * 1024;
    public const int MaxLabelLength = 2048;
    private readonly byte[] original;
    private readonly byte[] contents;
    private readonly byte[] payload;
    private readonly Dictionary<string, TextRecord> labels;

    public ReportLayout Layout { get; }

    private ReportDocument(byte[] original, byte[] contents, byte[] payload, ParseResult parsed)
    {
        this.original = original;
        this.contents = contents;
        this.payload = payload;
        var candidates = TextRecord.Find(payload, parsed.RawChunks);
        Layout = ReportLayout.From(parsed.Report!, candidates);
        var editable = Layout.Sections.SelectMany(s => s.Objects).Where(o => o.Editable)
            .Select(o => o.Name).ToHashSet(StringComparer.Ordinal);
        labels = candidates.Where(kv => editable.Contains(kv.Key)).ToDictionary(StringComparer.Ordinal);
    }

    public static ReportDocument Open(ReadOnlySpan<byte> file)
    {
        if (file.Length > MaxFileSize)
            throw new InvalidDataException("Choose a report of 16 MiB or less.");
        if (!file.StartsWith(new byte[] { 0xd0, 0xcf, 0x11, 0xe0, 0xa1, 0xb1, 0x1a, 0xe1 }))
            throw new InvalidDataException("Choose a binary Crystal Reports .rpt file.");

        byte[] original = file.ToArray();
        byte[] contents;
        try
        {
            using var input = new MemoryStream(original, writable: false);
            using var root = RootStorage.Open(input);
            if (!root.TryOpenStream("Contents", out var stream))
                throw new InvalidDataException("The file has no Crystal Reports Contents stream.");
            using (stream)
            {
                if (stream.Length > file.Length) throw new InvalidDataException("Invalid Contents stream size.");
                contents = new byte[(int)stream.Length];
                stream.ReadExactly(contents);
            }
        }
        catch (Exception ex) when (ex is FileFormatException or IOException or ArgumentException or InvalidOperationException or OverflowException)
        {
            throw new InvalidDataException("The report's compound file could not be read.", ex);
        }

        var payload = ContentsCodec.Decode(contents);
        TextRecord.ValidateFrames(payload);
        // The design view needs only the root definition. Give the parser that stream
        // alone so opening a report never expands its saved data, images or subreports.
        using var definition = new MemoryStream();
        using (var root = RootStorage.Create(definition, OpenMcdf.Version.V3, StorageModeFlags.LeaveOpen))
        using (var stream = root.CreateStream("Contents"))
            stream.Write(payload);
        definition.Position = 0;
        var parsed = RptParser.Parse(definition);
        if (!parsed.Success || parsed.Report is null || parsed.Report.Sections.Count == 0)
            throw new InvalidDataException("No supported report sections could be read.");
        return new(original, contents, payload, parsed);
    }

    /// <summary>Replace single-run static labels by object name. An empty edit set returns a byte-identical copy.</summary>
    public byte[] SaveCopy(IReadOnlyDictionary<string, string> edits)
    {
        ArgumentNullException.ThrowIfNull(edits);
        var replacements = new List<(TextRecord Record, string Value)>();
        foreach (var (name, value) in edits)
        {
            if (!labels.TryGetValue(name, out var record))
                throw new ArgumentException($"'{name}' is not an editable static label.", nameof(edits));
            if (value is null || !TextRecord.IsSupported(value))
                throw new ArgumentException($"Use one line of up to {MaxLabelLength} characters. Control characters and supplementary Unicode characters are unsupported.", nameof(edits));
            if (record.Text != value) replacements.Add((record, value));
        }
        if (replacements.Count == 0) return (byte[])original.Clone();

        using var updated = new MemoryStream();
        int cursor = 0;
        foreach (var (record, value) in replacements.OrderBy(pair => pair.Record.Offset))
        {
            updated.Write(payload, cursor, record.Offset - cursor);
            record.Write(updated, payload, value);
            cursor = record.End;
            if (updated.Length > ContentsCodec.MaxPayloadSize)
                throw new InvalidDataException("The edited report exceeds the supported layout size.");
        }
        updated.Write(payload, cursor, payload.Length - cursor);
        if (updated.Length > ContentsCodec.MaxPayloadSize)
            throw new InvalidDataException("The edited report exceeds the supported layout size.");
        byte[] encoded = ContentsCodec.Encode(updated.ToArray(), contents);

        using var output = new MemoryStream();
        output.Write(original);
        output.Position = 0;
        using (var root = RootStorage.Open(output, StorageModeFlags.LeaveOpen))
        using (var stream = root.OpenStream("Contents"))
        {
            stream.SetLength(encoded.Length);
            stream.Position = 0;
            stream.Write(encoded);
        }
        if (output.Length > MaxFileSize)
            throw new InvalidDataException("The edited report exceeds the 16 MiB file limit.");
        return output.ToArray();
    }
}
