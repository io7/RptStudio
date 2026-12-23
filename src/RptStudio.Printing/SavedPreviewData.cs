using System.Text.Json;
using Majorsilence.Crystal.Model;
using OpenMcdf;
using RptStudio.Core;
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

    internal static JsonDocument Read(byte[] report, ReportDefinition definition, ReportLayout layout, JsonElement previous, out SavedSubreportCounts? counts)
    {
        counts = null;
        ulong fuel = 500_000_000;
        int readBudget = PrintData.MaxJsonBytes;
        var children = PrintData.ScopedSubreports(definition, includeUnavailable: true).DistinctBy(c => c.Scope).ToArray();
        var available = AvailableScopes(layout).ToHashSet(StringComparer.Ordinal);
        foreach (var (placement, scope) in children)
            if (placement.Report == null || !available.Contains(scope))
                throw new InvalidDataException($"Cannot read the embedded design for {placement.Name} ({scope}).");
        var targets = children.Where(c => PrintData.TableAliases(c.Placement.Report!).Length > 0).ToArray();
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            PrintData.WriteRefreshSettings(writer, previous, includeSubreportParameters: true);
            // The report does not say when Crystal read them.
            default(DataClock).Write(writer);

            if (targets.Length > 0)
            {
                using var root = RootStorage.Open(new MemoryStream(report, writable: false));
                int total = 0;
                writer.WriteStartObject("subreports");
                foreach (var (sub, scope) in targets)
                {
                    string name = sub.ReportName.Length > 0 ? sub.ReportName : sub.SubreportName;
                    try
                    {
                        var file = ChildFile(root, scope);
                        using var rows = ReadRows(file, ref fuel, ref readBudget);
                        total += rows.RootElement.GetArrayLength();
                        writer.WritePropertyName(scope);
                        rows.RootElement.WriteTo(writer);
                    }
                    catch (InvalidDataException ex)
                    {
                        throw new InvalidDataException($"Saved rows for data-bound subreports are incomplete. {name} ({scope}): {ex.Message}", ex);
                    }
                }
                writer.WriteEndObject();
                counts = new(targets.Length, total);
            }

            writer.WritePropertyName("rows");
            if (targets.Length > 0 && PrintData.TableAliases(definition).Length == 0)
            {
                // A cover report can contain only subreports and have no table or cache of its own.
                writer.WriteStartArray();
                writer.WriteEndArray();
            }
            else
            {
                using var main = ReadRows(report, ref fuel, ref readBudget);
                main.RootElement.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        if (buffer.Length > PrintData.MaxJsonBytes) throw new InvalidDataException("The preview data exceeds 8 MiB.");
        return JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length));
    }

    private static IEnumerable<string> AvailableScopes(ReportLayout layout)
    {
        foreach (var child in layout.Subreports)
        {
            yield return child.Id;
            foreach (var scope in AvailableScopes(child.Layout)) yield return scope;
        }
    }

    private static byte[] ChildFile(Storage root, string scope)
    {
        Storage child = root;
        foreach (string slot in scope.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!child.TryOpenStorage("Subdocument " + slot, out var next))
                throw new InvalidDataException("The subreport storage is missing.");
            child = next;
        }
        // The saved-row reader opens a compound file at its root. Give it only the streams of this
        // design. Nested reports get their own scope and embedded images are immaterial to the cache.
        using var file = new MemoryStream();
        long copied = 0;
        byte[] chunk = new byte[65536];
        using (var target = RootStorage.Create(file, OpenMcdf.Version.V3, StorageModeFlags.LeaveOpen))
            foreach (var entry in child.EnumerateEntries())
                if (child.TryOpenStream(entry.Name, out var source))
                    using (source)
                    using (var output = target.CreateStream(entry.Name))
                    {
                        int read;
                        while ((read = source.Read(chunk, 0, chunk.Length)) > 0)
                        {
                            copied += read;
                            if (copied > ReportDocument.MaxFileSize)
                                throw new InvalidDataException("The embedded subreport exceeds the supported file size.");
                            output.Write(chunk, 0, read);
                        }
                    }
        return file.ToArray();
    }

    internal static JsonDocument ReadRows(byte[] report, ref ulong fuel, ref int budget)
    {
        try
        {
            var runtime = Runtime.Value;
            using var store = new Store(runtime.Engine);
            store.SetLimits(memorySize: 128 * 1024 * 1024);
            store.Fuel = fuel;
            // No directories, environment variables or I/O streams are inherited from the editor.
            store.SetWasiConfiguration(new WasiConfiguration());
            using var linker = new Linker(runtime.Engine);
            linker.DefineWasi();
            var instance = linker.Instantiate(store, runtime.Module);
            var memory = instance.GetMemory("memory")!;
            int start = instance.GetFunction<int, int>("input")!(report.Length);
            report.CopyTo(memory.GetSpan(start, report.Length));
            long result = instance.GetFunction<long>("saved_rows")!();
            fuel = store.Fuel;
            int length = (int)result;
            const string tooLarge = "The saved rows exceed the 8 MiB preview limit.";
            if (length < 0 || length > PrintData.MaxJsonBytes) throw new InvalidDataException(tooLarge);
            var payload = memory.GetSpan(result >>> 32, length);
            // The reader returns compact JSON. Only a row array spends the shared data
            // budget. A diagnostic object must still reach the caller after a large child.
            if (payload.StartsWith("{"u8))
            {
                using var diagnostic = JsonDocument.Parse(payload.ToArray());
                throw new InvalidDataException(diagnostic.RootElement.GetProperty("error").GetString());
            }
            if (length > budget) throw new InvalidDataException(tooLarge);
            if (!payload.StartsWith("["u8)) throw new InvalidDataException("The saved row reader returned an invalid response.");
            var rows = JsonDocument.Parse(payload.ToArray());
            budget -= length;
            return rows;
        }
        catch (WasmtimeException ex) { throw new InvalidDataException("The saved data exceeded the offline reader's execution limits.", ex); }
    }
}
