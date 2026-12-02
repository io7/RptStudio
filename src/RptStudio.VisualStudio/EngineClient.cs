using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Threading;
using System.Threading.Tasks;

namespace RptStudio.VisualStudio;

internal static class EngineClient
{
    public static async Task<TemplateLayout> InspectAsync(byte[] report)
    {
        var result = await RunAsync(report, null).ConfigureAwait(false);
        using var json = new MemoryStream(result);
        return (TemplateLayout)new DataContractJsonSerializer(typeof(TemplateLayout)).ReadObject(json);
    }

    public static Task<byte[]> SaveAsync(byte[] report, Dictionary<string, string> edits) =>
        RunAsync(report, edits);

    private static async Task<byte[]> RunAsync(byte[] report, Dictionary<string, string>? edits)
    {
        string folder = Path.GetDirectoryName(typeof(EngineClient).Assembly.Location);
        var start = new ProcessStartInfo(Path.Combine(folder, "Engine", "RptStudio.EditorHost.exe"),
            edits == null ? "inspect" : "save")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var process = Process.Start(start) ?? throw new IOException("Could not start the RptStudio report engine.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var registration = timeout.Token.Register(() =>
        {
            try { process.Kill(); }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
        });

        using var output = new MemoryStream();
        var readOutput = process.StandardOutput.BaseStream.CopyToAsync(output);
        var readError = process.StandardError.ReadToEndAsync();
        var wait = Task.Run(() => process.WaitForExit());
        try
        {
            using (var input = process.StandardInput.BaseStream)
            {
                if (edits != null)
                {
                    using var json = new MemoryStream();
                    var settings = new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true };
                    new DataContractJsonSerializer(typeof(Dictionary<string, string>), settings).WriteObject(json, edits);
                    byte[] length = BitConverter.GetBytes(checked((int)json.Length));
                    await input.WriteAsync(length, 0, length.Length).ConfigureAwait(false);
                    json.Position = 0;
                    await json.CopyToAsync(input).ConfigureAwait(false);
                }
                await input.WriteAsync(report, 0, report.Length).ConfigureAwait(false);
            }
        }
        catch (IOException)
        {
            // An engine that rejects its input can close the pipe before the last write.
            await wait.ConfigureAwait(false);
            if (process.ExitCode == 0) throw;
        }
        await Task.WhenAll(wait, readOutput, readError).ConfigureAwait(false);
        if (timeout.IsCancellationRequested) throw new IOException("The report engine timed out.");
        if (process.ExitCode != 0)
        {
            string detail = (await readError.ConfigureAwait(false)).Trim();
            throw new InvalidDataException(detail.Length > 0 ? detail : "The report engine could not process this file. Check that the x64 .NET 10 runtime is installed.");
        }
        return output.ToArray();
    }
}

// Projection of the core layout for the .NET Framework Visual Studio host.
[DataContract]
internal sealed class TemplateLayout
{
    [DataMember] public int WidthTwips { get; set; }
    [DataMember] public TemplateSection[] Sections { get; set; } = Array.Empty<TemplateSection>();
}

[DataContract]
internal sealed class TemplateSection
{
    [DataMember] public string Name { get; set; } = "";
    [DataMember] public int HeightTwips { get; set; }
    [DataMember] public bool Suppressed { get; set; }
    [DataMember] public TemplateObject[] Objects { get; set; } = Array.Empty<TemplateObject>();
}

[DataContract]
internal sealed class TemplateObject
{
    [DataMember] public string Name { get; set; } = "";
    [DataMember] public string Kind { get; set; } = "";
    [DataMember] public string Text { get; set; } = "";
    [DataMember] public bool Editable { get; set; }
    [DataMember] public TemplateBounds Bounds { get; set; } = new();
    [DataMember] public string? FontName { get; set; }
    [DataMember] public double? FontSize { get; set; }
    [DataMember] public bool Bold { get; set; }
    [DataMember] public bool Italic { get; set; }
    [DataMember] public bool Underline { get; set; }
    [DataMember] public string? Color { get; set; }
    [DataMember] public string? Background { get; set; }
    [DataMember] public string? Alignment { get; set; }
}

[DataContract]
internal sealed class TemplateBounds
{
    [DataMember] public int Left { get; set; }
    [DataMember] public int Top { get; set; }
    [DataMember] public int Width { get; set; }
    [DataMember] public int Height { get; set; }
}
