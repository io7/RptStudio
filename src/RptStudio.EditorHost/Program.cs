using System.Buffers.Binary;
using System.Text.Json;
using RptStudio.Core;

if (args is not (["inspect"] or ["save"]))
{
    Console.Error.WriteLine("Expected inspect or save.");
    return 2;
}

try
{
    using var input = Console.OpenStandardInput();
    using var output = Console.OpenStandardOutput();
    Dictionary<string, string>? edits = null;
    if (args[0] == "save")
    {
        // A length prefix separates the UTF-8 edit dictionary from the original binary file.
        byte[] prefix = new byte[4];
        input.ReadExactly(prefix);
        int count = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if (count is < 2 or > 8 * 1024 * 1024)
            throw new InvalidDataException("Invalid edit list size.");
        var json = new byte[count];
        input.ReadExactly(json);
        edits = JsonSerializer.Deserialize<Dictionary<string, string>>(json)
            ?? throw new InvalidDataException("Missing edit list.");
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
    if (edits is null) JsonSerializer.Serialize(output, report.Layout);
    else output.Write(report.SaveCopy(edits));
    return 0;
}
catch (Exception ex) when (ex is InvalidDataException or ArgumentException or IOException or JsonException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}
