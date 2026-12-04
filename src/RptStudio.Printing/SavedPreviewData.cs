using System.Text.Json;
using Majorsilence.Crystal.Model;
using Wasmtime;

namespace RptStudio.Printing;

internal static class SavedPreviewData
{
    private static readonly Lazy<(Engine Engine, Module Module)> Runtime = new(() =>
    {
        using var config = new Config().WithFuelConsumption(true);
        var engine = new Engine(config);
        using var wasm = typeof(SavedPreviewData).Assembly.GetManifestResourceStream("RptStudio.SavedRows.wasm")!;
        return (engine, Module.FromStream(engine, "saved report rows", wasm));
    });

    internal static JsonDocument Read(byte[] report, ReportDefinition definition, JsonElement previous)
    {
        if (PrintData.Descendants(definition).Any(child => PrintData.TableAliases(child.Report!).Length != 0))
            throw new InvalidDataException("Saved rows for data-bound subreports are unavailable in this preview.");
        try
        {
            var runtime = Runtime.Value;
            using var store = new Store(runtime.Engine);
            store.SetLimits(memorySize: 128 * 1024 * 1024);
            store.Fuel = 500_000_000;
            // No directories, environment variables or I/O streams are inherited from the editor.
            store.SetWasiConfiguration(new WasiConfiguration());
            using var linker = new Linker(runtime.Engine);
            linker.DefineWasi();
            var instance = linker.Instantiate(store, runtime.Module);
            var memory = instance.GetMemory("memory")!;
            int start = instance.GetFunction<int, int>("input")!(report.Length);
            report.CopyTo(memory.GetSpan(start, report.Length));
            long result = instance.GetFunction<long>("saved_rows")!();
            int length = (int)result;
            if (length is < 0 or > 8 * 1024 * 1024) throw new InvalidDataException("The saved rows exceed the 8 MiB preview limit.");
            using var rows = JsonDocument.Parse(memory.GetSpan(result >>> 32, length).ToArray());
            if (rows.RootElement.ValueKind == JsonValueKind.Object)
                throw new InvalidDataException(rows.RootElement.GetProperty("error").GetString());
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                if (previous.ValueKind == JsonValueKind.Object)
                    foreach (var property in previous.EnumerateObject())
                        if (property.Name is "parameters" or "reportDate") property.WriteTo(writer);
                writer.WritePropertyName("rows");
                rows.RootElement.WriteTo(writer);
                writer.WriteEndObject();
            }
            if (buffer.Length > 8 * 1024 * 1024) throw new InvalidDataException("The preview data exceeds 8 MiB.");
            return JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length));
        }
        catch (WasmtimeException ex) { throw new InvalidDataException("The saved data exceeded the offline reader's execution limits.", ex); }
    }
}
