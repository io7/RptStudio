using System.Buffers.Binary;
using System.Text.Encodings.Web;
using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;

namespace RptStudio.EditorHost;

// Each worker reads one command. Length-prefixed frames precede the optional report or PDF,
// which occupies the rest of the input. Commands with no file must never wait for end of input.
internal sealed class EditorProtocol(Stream input, Stream output, JsonSerializerOptions options)
{
    internal const int EditLimit = 8 * 1024 * 1024;
    internal const int PreviewLimit = EditLimit + 256 * 1024;
    internal const int ServerLimit = EditLimit + 512 * 1024;
    internal static readonly int ImportLimit = EditLimit + ImportTextBudget(ReportDocument.MaxFileSize);

    internal void Json<T>(T result)
    {
        // The desktop editors decode this pipe as UTF-8 JSON. A refreshed snapshot
        // shares the reply with a base64 PDF. HTML escaping can expand a single
        // plus sign in the snapshot to six bytes and exceed the 64 MiB pipe limit.
        var response = result is PrintedReport { RefreshedData: not null }
            ? new JsonSerializerOptions(options) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }
            : options;
        JsonSerializer.Serialize(output, result, response);
    }
    internal void Report(byte[] file) => output.Write(file);

    internal EditorRequest Request(int limit = EditLimit) => new(ReadFrame(1, limit), options);

    internal (byte[] Previous, NewSubreportClock[]? Children) Clocks()
    {
        var previous = ReadFrame(0, ReportDocument.MaxFileSize);
        var origins = ReadFrame(0, 64 * 1024);
        var children = origins.Length == 0 ? null : JsonSerializer.Deserialize<NewSubreportClock[]>(origins, options);
        return (previous, children);
    }

    internal ReportDocument OpenReport()
    {
        using var file = ReadFile(ReportDocument.MaxFileSize, "Choose a report of 16 MiB or less.");
        return ReportDocument.Open(file.GetBuffer().AsSpan(0, (int)file.Length));
    }

    // Printing must open its own layout without loading the parameter editor's definitions.
    internal byte[] Template() => ReadFile(ReportDocument.MaxFileSize, "Choose a report of 16 MiB or less.").ToArray();
    internal byte[] Pdf() => ReadFile(PrintedReport.MaxPdfSize, "The printed PDF exceeds 32 MiB.").ToArray();

    // A print job stays connected to its editor. The PDF has a length, and closing the input stops the job.
    internal byte[] PdfFrame() => ReadFrame(1, PrintedReport.MaxPdfSize);
    internal CancellationTokenSource StopWhenInputCloses()
    {
        var stop = new CancellationTokenSource();
        _ = Task.Run(() =>
        {
            try { while (input.Read(new byte[16]) != 0) { } }
            catch (IOException) { }
            stop.Cancel();
        });
        return stop;
    }

    private MemoryStream ReadFile(int limit, string message)
    {
        var file = new MemoryStream();
        var buffer = new byte[65536];
        int read;
        while ((read = input.Read(buffer)) != 0)
        {
            if (file.Length + read > limit) throw new InvalidDataException(message);
            file.Write(buffer, 0, read);
        }
        return file;
    }

    private byte[] ReadFrame(int minimum, int maximum)
    {
        Span<byte> prefix = stackalloc byte[4];
        input.ReadExactly(prefix);
        int count = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if (count < minimum || count > maximum) throw new InvalidDataException("Invalid edit list size.");
        var data = new byte[count];
        input.ReadExactly(data);
        return data;
    }

    // The .NET Framework serializer can escape a slash in base64.
    internal static int ImportTextBudget(int length) => ((length + 2) / 3) * 4 * 2;
}

internal readonly record struct EditorRequest(byte[] Payload, JsonSerializerOptions Options)
{
    public T Read<T>() => Deserialize<T>(Options);
    public T Change<T>(bool versioned = false) => Deserialize<T>(NativeEdit.JsonOptions(versioned));

    private T Deserialize<T>(JsonSerializerOptions options) =>
        JsonSerializer.Deserialize<T>(Payload, options) ?? throw new InvalidDataException("Missing editor request.");

    // Only an actual embedded report earns an allowance beyond the ordinary edit budget.
    public void CheckEditSize(NewControl? insert)
    {
        int size = insert is { Kind: "Subreport", Report: { } embedded } ? embedded.Length : 0;
        if (size > ReportDocument.MaxFileSize || Payload.Length > EditorProtocol.EditLimit + EditorProtocol.ImportTextBudget(size))
            throw new InvalidDataException("The edit or the embedded report exceeds the supported size.");
    }
}
