using System.Buffers.Binary;
using System.Text.Json;
using RptStudio;
using RptStudio.Core;

var jsonOptions = args is [_, "--web"] ? JsonSerializerOptions.Web : JsonSerializerOptions.Default;
if (args.Length == 0 || args.Length > 2 || (args.Length == 2 && args[1] != "--web") ||
    args[0] is not ("inspect" or "save" or "save-design" or "insert-control" or "edit-v1" or "preview-grid" or "preview-row" or "commit-file"))
{
    Console.Error.WriteLine("Unknown editor command or protocol version. Expected inspect, save, save-design, insert-control, edit-v1, preview-grid, preview-row or commit-file.");
    return 2;
}

try
{
    using var input = Console.OpenStandardInput();
    using var output = Console.OpenStandardOutput();
    byte[]? json = null;
    if (args[0] != "inspect")
    {
        // A length prefix separates the UTF-8 edit dictionary from the original binary file.
        byte[] prefix = new byte[4];
        input.ReadExactly(prefix);
        int count = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if (count is < 2 or > 8 * 1024 * 1024)
            throw new InvalidDataException("Invalid edit list size.");
        json = new byte[count];
        input.ReadExactly(json);
    }

    if (args[0] == "commit-file")
    {
        var commit = ReadWrite<FileCommit>();
        EditorFile.Commit(commit.Destination, commit.StagingId,
            commit.ExpectedHash == null ? null : Convert.FromHexString(commit.ExpectedHash));
        JsonSerializer.Serialize(output, true);
        return 0;
    }

    using var file = new MemoryStream();
    var buffer = new byte[65536];
    int read;
    while ((read = input.Read(buffer)) != 0)
    {
        if (file.Length + read > ReportDocument.MaxFileSize)
            throw new InvalidDataException("Choose a report of 16 MiB or less.");
        file.Write(buffer, 0, read);
    }
    var report = ReportDocument.Open(file.GetBuffer().AsSpan(0, (int)file.Length));
    switch (args[0])
    {
        case "inspect": JsonSerializer.Serialize(output, report.Layout, jsonOptions); break;
        case "save": output.Write(report.SaveCopy(ReadWrite<Dictionary<string, string>>())); break;
        case "save-design": output.Write(report.SaveDesign(ReadWrite<DesignChanges>())); break;
        case "insert-control": output.Write(report.InsertControl(ReadWrite<NewControl>())); break;
        case "edit-v1": output.Write(ReadWrite<NativeEdit>().Apply(report)); break;
        case "preview-grid":
            var inputGrid = Read<GridRequest>();
            JsonSerializer.Serialize(output, report.PreviewCrossTab(inputGrid.Id, inputGrid.Data, inputGrid.Measure), jsonOptions);
            break;
        case "preview-row":
            var row = Read<GridRequest>();
            JsonSerializer.Serialize(output, report.PreviewRow(row.Id, row.Data), jsonOptions);
            break;
    }
    T Read<T>() => JsonSerializer.Deserialize<T>(json!, jsonOptions) ?? throw new InvalidDataException("Missing editor request.");
    T ReadWrite<T>() => JsonSerializer.Deserialize<T>(json!, NativeEdit.JsonOptions(args[0] == "edit-v1"))
        ?? throw new InvalidDataException("Missing editor request.");
    return 0;
}
catch (Exception ex) when (ex is InvalidDataException or ArgumentException or IOException or JsonException or FormatException or UnauthorizedAccessException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

internal sealed record GridRequest(string Id, string Data, int Measure = 0);
internal sealed record FileCommit(string Destination, Guid StagingId, string? ExpectedHash);
